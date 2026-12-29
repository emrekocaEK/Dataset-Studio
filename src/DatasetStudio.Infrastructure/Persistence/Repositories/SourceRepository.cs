using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Persistence.Repositories;

public sealed class SourceRepository : ISourceRepository
{
    private readonly AppDbContext _db;

    public SourceRepository(AppDbContext db) => _db = db;

    public Task<Source?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.Sources.FirstOrDefaultAsync(s => s.Id == id, ct);

    public async Task<bool> AddIfNewAsync(Source source, CancellationToken ct = default)
    {
        var status = source.Status.ToString();
        var method = source.DiscoveryMethod.ToString();
        var docKind = source.DocumentKind.ToString();
        var stage = source.ProcessingStage.ToString();
        var collectionMode = source.CollectionMode.ToString();
        var downloadMode = source.DownloadMode.ToString();
        var now = source.CreatedAt == default ? DateTimeOffset.UtcNow : source.CreatedAt.ToUniversalTime();
        var columnsJson = string.IsNullOrWhiteSpace(source.ColumnsJson) ? "[]" : source.ColumnsJson;
        var suitabilityJson = string.IsNullOrWhiteSpace(source.SuitabilityJson) ? "{}" : source.SuitabilityJson;

        var affected = await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Sources" (
                "Id", "CreatedAt", "ProjectId", "JobId", "Url", "NormalizedUrl", "Domain",
                "DiscoveryMethod", "Depth", "Status", "Attempts", "NextAttemptAt",
                "LockedBy", "LockedUntil", "ContentType", "DocumentKind", "Title",
                "LastError", "RecordCount",
                "ProcessingStage", "CollectionMode", "DownloadMode", "DatasetCandidateId",
                "SplitHint", "ExpectedSizeBytes", "ExpectedRowCount", "VerifiedRowCount",
                "MalformedRowCount", "License", "OriginalFileName",
                "ColumnsJson", "SuitabilityJson"
            )
            VALUES (
                {source.Id}, {now}, {source.ProjectId}, {source.JobId}, {source.Url}, {source.NormalizedUrl}, {source.Domain},
                {method}, {source.Depth}, {status}, {source.Attempts}, {source.NextAttemptAt},
                {source.LockedBy}, {source.LockedUntil}, {source.ContentType}, {docKind}, {source.Title},
                {source.LastError}, {source.RecordCount},
                {stage}, {collectionMode}, {downloadMode}, {source.DatasetCandidateId},
                {source.SplitHint}, {source.ExpectedSizeBytes}, {source.ExpectedRowCount}, {source.VerifiedRowCount},
                {source.MalformedRowCount}, {source.License}, {source.OriginalFileName},
                {columnsJson}::jsonb, {suitabilityJson}::jsonb
            )
            ON CONFLICT ("JobId", "NormalizedUrl") DO NOTHING
            """, ct);

        return affected > 0;
    }

    public async Task<Source?> ClaimNextPendingAsync(
        Guid jobId,
        string instanceId,
        int lockSeconds,
        int maxAttempts,
        CancellationToken ct = default)
    {
        var effectiveMax = Math.Max(1, maxAttempts);
        var ids = await _db.Database.SqlQuery<Guid>($"""
            UPDATE "Sources"
            SET "Status" = 'Fetching',
                "LockedBy" = {instanceId},
                "LockedUntil" = now() + make_interval(secs => {lockSeconds})
            WHERE "Id" = (
                SELECT "Id" FROM "Sources"
                WHERE "JobId" = {jobId}
                  AND "Status" = 'Pending'
                  AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= now())
                  AND "Attempts" < {effectiveMax}
                ORDER BY "Depth", "CreatedAt"
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            RETURNING "Id" AS "Value"
            """).ToListAsync(ct);

        if (ids.Count == 0)
            return null;

        return await _db.Sources.FirstOrDefaultAsync(s => s.Id == ids[0], ct);
    }

    public async Task<IReadOnlyList<Source>> ListByJobAsync(
        Guid jobId,
        SourceStatus? status = null,
        int page = 1,
        int pageSize = 100,
        CancellationToken ct = default)
    {
        var q = _db.Sources.AsNoTracking().Where(s => s.JobId == jobId);
        if (status.HasValue)
            q = q.Where(s => s.Status == status.Value);

        var p = Math.Max(1, page);
        var ps = Math.Clamp(pageSize, 1, 500);
        return await q
            .OrderByDescending(s => s.CreatedAt)
            .Skip((p - 1) * ps)
            .Take(ps)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Source>> ListByProjectAsync(
        Guid projectId,
        int page = 1,
        int pageSize = 100,
        CancellationToken ct = default)
    {
        var p = Math.Max(1, page);
        var ps = Math.Clamp(pageSize, 1, 500);
        return await _db.Sources.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.CreatedAt)
            .Skip((p - 1) * ps)
            .Take(ps)
            .ToListAsync(ct);
    }

    public Task<int> CountAsync(
        Guid? ownerId = null,
        Guid? jobId = null,
        Guid? projectId = null,
        SourceStatus? status = null,
        CancellationToken ct = default)
    {
        var q = _db.Sources.AsNoTracking().AsQueryable();
        if (ownerId.HasValue)
            q = q.Where(s => s.Project != null && s.Project.OwnerId == ownerId.Value);
        if (jobId.HasValue)
            q = q.Where(s => s.JobId == jobId.Value);
        if (projectId.HasValue)
            q = q.Where(s => s.ProjectId == projectId.Value);
        if (status.HasValue)
            q = q.Where(s => s.Status == status.Value);
        return q.CountAsync(ct);
    }

    public Task<int> CountByDomainAsync(Guid jobId, string domain, CancellationToken ct = default)
        => _db.Sources.AsNoTracking()
            .CountAsync(s => s.JobId == jobId && s.Domain == domain, ct);

    public Task<int> ResetStaleFetchingAsync(Guid? jobId = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var q = _db.Sources.Where(s => s.Status == SourceStatus.Fetching);
        if (jobId.HasValue)
            q = q.Where(s => s.JobId == jobId.Value);
        else
            q = q.Where(s => s.LockedUntil == null || s.LockedUntil < now);

        return q.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, SourceStatus.Pending)
            .SetProperty(x => x.LockedBy, (string?)null)
            .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null), ct);
    }

    public Task<int> ResetFailedForRetryAsync(Guid jobId, CancellationToken ct = default)
        => _db.Sources
            .Where(s => s.JobId == jobId && s.Status == SourceStatus.Failed)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, SourceStatus.Pending)
                .SetProperty(x => x.Attempts, 0)
                .SetProperty(x => x.NextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(x => x.LockedBy, (string?)null)
                .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(x => x.LastError, (string?)null), ct);

    public async Task AddFetchAsync(SourceFetch fetch, CancellationToken ct = default)
        => await _db.SourceFetches.AddAsync(fetch, ct);

    public Task<SourceFetch?> GetLatestFetchAsync(Guid sourceId, CancellationToken ct = default)
        => _db.SourceFetches.AsNoTracking()
            .Where(f => f.SourceId == sourceId)
            .OrderByDescending(f => f.FetchedAt)
            .FirstOrDefaultAsync(ct);

    public Task<SourceFetch?> GetFetchByIdAsync(Guid fetchId, CancellationToken ct = default)
        => _db.SourceFetches.AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == fetchId, ct);

    public void Update(Source source) => _db.Sources.Update(source);

    public async Task<IReadOnlyDictionary<DiscoveryMethod, int>> CountByDiscoveryMethodAsync(
        Guid? ownerId,
        bool onlyAddedTables = true,
        CancellationToken ct = default)
    {
        var q = _db.Sources.AsNoTracking().AsQueryable();
        if (onlyAddedTables)
            q = q.Where(s => s.Status == SourceStatus.Done && s.RecordCount > 0 && s.Project != null && !s.Project.IsArchived);
        if (ownerId.HasValue)
            q = q.Where(s => s.Project != null && s.Project.OwnerId == ownerId.Value);

        var rows = await q
            .GroupBy(s => s.DiscoveryMethod)
            .Select(g => new { Method = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        return rows.ToDictionary(x => x.Method, x => x.Count);
    }

    public async Task<IReadOnlyDictionary<DocumentKind, int>> CountByDocumentKindAsync(
        Guid? ownerId,
        bool onlyAddedTables = true,
        CancellationToken ct = default)
    {
        var q = _db.Sources.AsNoTracking().AsQueryable();
        if (onlyAddedTables)
            q = q.Where(s => s.Status == SourceStatus.Done && s.RecordCount > 0 && s.Project != null && !s.Project.IsArchived);
        if (ownerId.HasValue)
            q = q.Where(s => s.Project != null && s.Project.OwnerId == ownerId.Value);

        var rows = await q
            .GroupBy(s => s.DocumentKind)
            .Select(g => new { Kind = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        return rows.ToDictionary(x => x.Kind, x => x.Count);
    }

    public async Task<SourceFetch?> FindVerifiedCachedFetchAsync(
        Guid? projectId,
        string? normalizedUrl,
        string? expectedChecksum,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(expectedChecksum))
        {
            var clean = expectedChecksum.Trim();
            if (clean.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                clean = clean[7..];

            var byHash = _db.SourceFetches.AsNoTracking()
                .Where(f => !f.IsPartial && f.StoragePath != null && f.Sha256 == clean && f.ByteSize > 0);
            if (projectId.HasValue)
            {
                var projMatch = await byHash
                    .Where(f => f.Source != null && f.Source.ProjectId == projectId.Value)
                    .OrderByDescending(f => f.FetchedAt)
                    .FirstOrDefaultAsync(ct);
                if (projMatch is not null)
                    return projMatch;
            }
        }

        if (!string.IsNullOrWhiteSpace(normalizedUrl))
        {
            var byUrl = _db.SourceFetches.AsNoTracking()
                .Where(f => !f.IsPartial && f.StoragePath != null && f.ByteSize > 0 && f.Sha256 != null &&
                            f.Source != null && f.Source.NormalizedUrl == normalizedUrl);
            if (projectId.HasValue)
            {
                var projMatch = await byUrl
                    .Where(f => f.Source!.ProjectId == projectId.Value)
                    .OrderByDescending(f => f.FetchedAt)
                    .FirstOrDefaultAsync(ct);
                if (projMatch is not null)
                    return projMatch;
            }
        }

        return null;
    }

    public async Task<Source?> FindExistingInProjectAsync(
        Guid projectId,
        Guid? candidateId,
        IReadOnlyCollection<string> normalizedUrls,
        CancellationToken ct = default)
    {
        var urlList = normalizedUrls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!candidateId.HasValue && urlList.Count == 0)
            return null;

        var q = _db.Sources.AsNoTracking()
            .Where(s => s.ProjectId == projectId &&
                        ((s.Status == SourceStatus.Done && s.RecordCount > 0) ||
                         ((s.Status == SourceStatus.Pending || s.Status == SourceStatus.Fetching) &&
                          s.Job != null &&
                          (s.Job.Status == ResearchJobStatus.Queued || s.Job.Status == ResearchJobStatus.Running || s.Job.Status == ResearchJobStatus.Paused))));

        if (candidateId.HasValue && urlList.Count > 0)
        {
            var cid = candidateId.Value;
            q = q.Where(s => s.DatasetCandidateId == cid || urlList.Contains(s.NormalizedUrl));
        }
        else if (candidateId.HasValue)
        {
            var cid = candidateId.Value;
            q = q.Where(s => s.DatasetCandidateId == cid);
        }
        else
        {
            q = q.Where(s => urlList.Contains(s.NormalizedUrl));
        }

        return await q
            .OrderByDescending(s => s.Status == SourceStatus.Done)
            .ThenByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct);
    }

    public Task<int> DeleteByIdAsync(Guid sourceId, CancellationToken ct = default)
        => _db.Sources.Where(s => s.Id == sourceId).ExecuteDeleteAsync(ct);

    public async Task<IReadOnlyList<Source>> ListCompletedDatasetsAsync(
        Guid? ownerId,
        Guid? projectId = null,
        CancellationToken ct = default)
    {
        var q = _db.Sources.AsNoTracking()
            .Include(s => s.Project)
            .Where(s => s.Status == SourceStatus.Done && s.RecordCount > 0);

        if (ownerId.HasValue)
            q = q.Where(s => s.Project != null && s.Project.OwnerId == ownerId.Value && !s.Project.IsArchived);
        else
            q = q.Where(s => s.Project != null && !s.Project.IsArchived);

        if (projectId.HasValue)
            q = q.Where(s => s.ProjectId == projectId.Value);

        return await q
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
    }
}
