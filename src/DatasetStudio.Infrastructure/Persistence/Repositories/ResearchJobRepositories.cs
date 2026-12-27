using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Persistence.Repositories;

public sealed class ResearchJobRepository : IResearchJobRepository
{
    private readonly AppDbContext _db;

    public ResearchJobRepository(AppDbContext db) => _db = db;

    public Task<ResearchJob?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.ResearchJobs
            .Include(j => j.Project)
            .FirstOrDefaultAsync(j => j.Id == id, ct);

    public async Task<IReadOnlyList<ResearchJob>> ListAsync(
        Guid? ownerId,
        Guid? projectId = null,
        ResearchJobStatus? status = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        var q = _db.ResearchJobs.AsNoTracking().Include(j => j.Project).AsQueryable();

        if (ownerId.HasValue)
            q = q.Where(j => j.Project != null && j.Project.OwnerId == ownerId.Value);

        if (projectId.HasValue)
            q = q.Where(j => j.ProjectId == projectId.Value);

        if (status.HasValue)
            q = q.Where(j => j.Status == status.Value);

        return await q
            .OrderByDescending(j => j.CreatedAt)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync(ct);
    }

    public Task<int> CountByStatusAsync(Guid? ownerId, ResearchJobStatus status, CancellationToken ct = default)
    {
        var q = _db.ResearchJobs.AsNoTracking().Where(j => j.Status == status);
        if (ownerId.HasValue)
            q = q.Where(j => j.Project != null && j.Project.OwnerId == ownerId.Value);
        return q.CountAsync(ct);
    }

    public async Task AddAsync(ResearchJob job, CancellationToken ct = default)
        => await _db.ResearchJobs.AddAsync(job, ct);

    public void Update(ResearchJob job) => _db.ResearchJobs.Update(job);

    public async Task<Guid?> TryClaimNextAsync(string instanceId, int leaseSeconds, CancellationToken ct = default)
    {
        var ids = await _db.Database.SqlQuery<Guid>($"""
            UPDATE "ResearchJobs"
            SET "OwnerInstanceId" = {instanceId},
                "LeaseExpiresAt" = now() + make_interval(secs => {leaseSeconds}),
                "HeartbeatAt" = now(),
                "StartedAt" = COALESCE("StartedAt", now()),
                "Status" = 'Running'
            WHERE "Id" = (
                SELECT "Id" FROM "ResearchJobs"
                WHERE ("Status" = 'Queued' OR ("Status" = 'Running' AND ("LeaseExpiresAt" IS NULL OR "LeaseExpiresAt" < now())))
                ORDER BY "CreatedAt"
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            RETURNING "Id" AS "Value"
            """).ToListAsync(ct);

        return ids.Count > 0 ? ids[0] : null;
    }

    public async Task<bool> RenewLeaseAsync(
        Guid jobId,
        string instanceId,
        int leaseSeconds,
        long elapsedDeltaSeconds,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var leaseUntil = now.AddSeconds(leaseSeconds);
        var delta = Math.Max(0, elapsedDeltaSeconds);

        var updated = await _db.ResearchJobs
            .Where(j => j.Id == jobId && j.OwnerInstanceId == instanceId && j.Status == ResearchJobStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.LeaseExpiresAt, leaseUntil)
                .SetProperty(j => j.HeartbeatAt, now)
                .SetProperty(j => j.ElapsedSeconds, j => j.ElapsedSeconds + delta), ct);

        return updated > 0;
    }

    public async Task ReleaseAsync(
        Guid jobId,
        string instanceId,
        ResearchJobStatus newStatus,
        string? stopReason = null,
        string? lastError = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var completedAt = ResearchJobStateMachine.IsTerminal(newStatus) ? (DateTimeOffset?)now : null;

        await _db.ResearchJobs
            .Where(j => j.Id == jobId && (j.OwnerInstanceId == instanceId || j.OwnerInstanceId == null))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, newStatus)
                .SetProperty(j => j.RequestedAction, RequestedAction.None)
                .SetProperty(j => j.OwnerInstanceId, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(j => j.HeartbeatAt, now)
                .SetProperty(j => j.StopReason, stopReason)
                .SetProperty(j => j.LastError, lastError)
                .SetProperty(j => j.CompletedAt, completedAt), ct);
    }

    public Task RequestActionAsync(Guid jobId, RequestedAction action, CancellationToken ct = default)
        => _db.ResearchJobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.RequestedAction, action), ct);

    public Task<RequestedAction> GetRequestedActionAsync(Guid jobId, CancellationToken ct = default)
        => _db.ResearchJobs.AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => j.RequestedAction)
            .FirstOrDefaultAsync(ct);

    public Task IncrementCountersAsync(Guid jobId, JobCounterDelta delta, CancellationToken ct = default)
        => _db.ResearchJobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.DiscoveredCount, j => j.DiscoveredCount + delta.Discovered)
                .SetProperty(j => j.ProcessedCount, j => j.ProcessedCount + delta.Processed)
                .SetProperty(j => j.SucceededCount, j => j.SucceededCount + delta.Succeeded)
                .SetProperty(j => j.FailedCount, j => j.FailedCount + delta.Failed)
                .SetProperty(j => j.RecordCount, j => j.RecordCount + delta.Records), ct);

    public Task MarkSeededAsync(Guid jobId, CancellationToken ct = default)
        => _db.ResearchJobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.IsSeeded, true), ct);

    public async Task<int> RecoverOrphanedJobsAsync(bool resumeInterrupted, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var orphanedIds = await _db.ResearchJobs.AsNoTracking()
            .Where(j => j.Status == ResearchJobStatus.Running && (j.LeaseExpiresAt == null || j.LeaseExpiresAt < now))
            .Select(j => j.Id)
            .ToListAsync(ct);

        if (orphanedIds.Count == 0)
            return 0;

        var targetStatus = resumeInterrupted ? ResearchJobStatus.Queued : ResearchJobStatus.Paused;
        var message = resumeInterrupted
            ? "Recovered after restart."
            : "Interrupted by restart — resume manually.";

        var affected = await _db.ResearchJobs
            .Where(j => orphanedIds.Contains(j.Id) && j.Status == ResearchJobStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, targetStatus)
                .SetProperty(j => j.OwnerInstanceId, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTimeOffset?)null)
                .SetProperty(j => j.RequestedAction, RequestedAction.None), ct);

        foreach (var id in orphanedIds)
        {
            await _db.JobEvents.AddAsync(new JobEvent
            {
                JobId = id,
                Timestamp = now,
                Level = EventLevel.Warning,
                Message = message,
                CreatedAt = now
            }, ct);
        }
        await _db.SaveChangesAsync(ct);

        return affected;
    }

    public Task<int> DeleteByIdAsync(Guid jobId, CancellationToken ct = default)
        => _db.ResearchJobs.Where(j => j.Id == jobId).ExecuteDeleteAsync(ct);

    public Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default)
        => _db.ResearchJobs.Where(j => j.ProjectId == projectId).ExecuteDeleteAsync(ct);
}

public sealed class JobEventRepository : IJobEventRepository
{
    private readonly AppDbContext _db;

    public JobEventRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(JobEvent evt, CancellationToken ct = default)
        => await _db.JobEvents.AddAsync(evt, ct);

    public async Task<IReadOnlyList<JobEvent>> ListByJobAsync(
        Guid jobId,
        DateTimeOffset? after = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        var q = _db.JobEvents.AsNoTracking().Where(e => e.JobId == jobId);
        if (after.HasValue)
            q = q.Where(e => e.Timestamp > after.Value);

        return await q
            .OrderByDescending(e => e.Timestamp)
            .Take(Math.Clamp(limit, 1, 1000))
            .OrderBy(e => e.Timestamp)
            .ToListAsync(ct);
    }
}
