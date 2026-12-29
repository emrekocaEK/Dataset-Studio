using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using FluentValidation;

namespace DatasetStudio.Application.Services;

public sealed class ResearchJobService : IResearchJobService
{
    private readonly IResearchJobRepository _jobs;
    private readonly IProjectRepository _projects;
    private readonly IJobEventRepository _events;
    private readonly ISourceRepository _sources;
    private readonly ISchemaRepository _schemas;
    private readonly SchemaService _schemaService;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IResearchProgressNotifier _notifier;
    private readonly IValidator<CreateResearchJobRequest> _createValidator;

    public ResearchJobService(
        IResearchJobRepository jobs,
        IProjectRepository projects,
        IJobEventRepository events,
        ISourceRepository sources,
        ISchemaRepository schemas,
        SchemaService schemaService,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit,
        IResearchProgressNotifier notifier,
        IValidator<CreateResearchJobRequest> createValidator)
    {
        _jobs = jobs;
        _projects = projects;
        _events = events;
        _sources = sources;
        _schemas = schemas;
        _schemaService = schemaService;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
        _notifier = notifier;
        _createValidator = createValidator;
    }

    public async Task<Result<IReadOnlyList<ResearchJobSummaryDto>>> ListAsync(
        Guid? projectId = null,
        ResearchJobStatus? status = null,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<ResearchJobSummaryDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        Guid? ownerFilter = _currentUser.IsAdmin ? null : userResult.Value;
        var jobs = await _jobs.ListAsync(ownerFilter, projectId, status, limit: 200, ct: ct);

        var projectNames = new Dictionary<Guid, string>();
        var list = new List<ResearchJobSummaryDto>(jobs.Count);
        foreach (var j in jobs)
        {
            if (!projectNames.TryGetValue(j.ProjectId, out var name))
            {
                name = j.Project?.Name ?? (await _projects.GetByIdAsync(j.ProjectId, ct))?.Name ?? "Project";
                projectNames[j.ProjectId] = name;
            }
            list.Add(ServiceHelpers.ToSummaryDto(j, name));
        }

        return Result<IReadOnlyList<ResearchJobSummaryDto>>.Success(list);
    }

    public async Task<Result<ResearchJobSummaryDto>> GetAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result<ResearchJobSummaryDto>.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        return Result<ResearchJobSummaryDto>.Success(ServiceHelpers.ToSummaryDto(job, project.Name));
    }

    public async Task<Result<ResearchJobSummaryDto>> CreateAndStartAsync(
        CreateResearchJobRequest request,
        CancellationToken ct = default)
    {
        var validation = await _createValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Result<ResearchJobSummaryDto>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, request.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<ResearchJobSummaryDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var userId = _currentUser.UserId!.Value;

        ResearchJob? job = null;
        Result<DatasetSchema>? schemaFailure = null;

        await _uow.ExecuteInTransactionAsync(async innerCt =>
        {
            DatasetSchema schema;
            if (request.NewColumns is { Count: > 0 })
            {
                var schemaRes = await _schemaService.CreateNextVersionAsync(project, request.NewColumns, innerCt);
                if (schemaRes.IsFailure)
                {
                    schemaFailure = schemaRes;
                    return;
                }
                schema = schemaRes.Value!;
            }
            else
            {
                schema = await _schemaService.EnsureSchemaExistsAsync(project, innerCt);
            }

            // Guarantee SchemaId really exists in DatasetSchemas before inserting ResearchJob (prevents FK 23503)
            Guid? verifiedSchemaId = schema.Id != Guid.Empty && await _schemas.ExistsAsync(schema.Id, project.Id, innerCt)
                ? schema.Id
                : null;

            job = new ResearchJob
            {
                ProjectId = project.Id,
                SchemaId = verifiedSchemaId,
                Name = request.Name.Trim(),
                Topic = string.IsNullOrWhiteSpace(request.Topic) ? project.Topic : request.Topic.Trim(),
                Kind = JobKind.Research,
                Status = ResearchJobStatus.Queued,
                RequestedAction = RequestedAction.None,
                CreatedById = userId,
                CreatedAt = _clock.UtcNow
            };
            job.SetOptions(request.Options);

            await _jobs.AddAsync(job, innerCt);
            await _events.AddAsync(new JobEvent
            {
                JobId = job.Id,
                Timestamp = _clock.UtcNow,
                Level = EventLevel.Info,
                Message = "Research job queued."
            }, innerCt);

            project.UpdatedAt = _clock.UtcNow;
            _projects.Update(project);
            await _uow.SaveChangesAsync(innerCt);
        }, ct);

        if (schemaFailure is not null)
            return Result<ResearchJobSummaryDto>.Failure(schemaFailure.ErrorCode!, schemaFailure.ErrorMessage!);

        await _audit.LogAsync("job.created", "ResearchJob", job!.Id.ToString(), project.Id, new
        {
            name = job.Name,
            topic = job.Topic,
            urlCount = request.Options.Urls.Count,
            autoDiscover = request.Options.AutoDiscover
        }, ct);

        await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, null, null, _clock.UtcNow), ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);

        return Result<ResearchJobSummaryDto>.Success(ServiceHelpers.ToSummaryDto(job, project.Name));
    }

    public async Task<Result> PauseAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        if (!ResearchJobStateMachine.CanTransition(job.Status, ResearchJobStatus.Paused))
            return Result.Failure(ErrorCodes.InvalidState, $"Cannot pause job in status {job.Status}.");

        if (job.Status == ResearchJobStatus.Queued)
        {
            job.Status = ResearchJobStatus.Paused;
            job.RequestedAction = RequestedAction.None;
            _jobs.Update(job);
            await _uow.SaveChangesAsync(ct);
            await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, null, null, _clock.UtcNow), ct);
        }
        else
        {
            await _jobs.RequestActionAsync(job.Id, RequestedAction.Pause, ct);
        }

        await AddEventAsync(job.Id, EventLevel.Info, "Pause requested.", ct);
        await _audit.LogAsync("job.pause_requested", "ResearchJob", job.Id.ToString(), project.Id, ct: ct);
        return Result.Success();
    }

    public async Task<Result> ResumeAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        if (job.Status is not (ResearchJobStatus.Paused or ResearchJobStatus.Stopped or ResearchJobStatus.Failed))
            return Result.Failure(ErrorCodes.InvalidState, $"Cannot resume job in status {job.Status}.");

        job.Status = ResearchJobStatus.Queued;
        job.RequestedAction = RequestedAction.None;
        job.OwnerInstanceId = null;
        job.LeaseExpiresAt = null;
        job.CompletedAt = null;
        job.StopReason = null;
        _jobs.Update(job);
        await _uow.SaveChangesAsync(ct);

        await AddEventAsync(job.Id, EventLevel.Info, "Job resumed and re-queued.", ct);
        await _audit.LogAsync("job.resumed", "ResearchJob", job.Id.ToString(), project.Id, ct: ct);
        await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, null, null, _clock.UtcNow), ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);
        return Result.Success();
    }

    public async Task<Result> StopAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        if (!ResearchJobStateMachine.CanTransition(job.Status, ResearchJobStatus.Stopped))
            return Result.Failure(ErrorCodes.InvalidState, $"Cannot stop job in status {job.Status}.");

        if (job.Status is ResearchJobStatus.Queued or ResearchJobStatus.Paused)
        {
            job.Status = ResearchJobStatus.Stopped;
            job.RequestedAction = RequestedAction.None;
            job.CompletedAt = _clock.UtcNow;
            job.StopReason = "UserStopped";
            job.OwnerInstanceId = null;
            job.LeaseExpiresAt = null;
            _jobs.Update(job);
            await _uow.SaveChangesAsync(ct);
            await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, "UserStopped", null, _clock.UtcNow), ct);
            await _notifier.DashboardChangedAsync(project.OwnerId, ct);
        }
        else
        {
            await _jobs.RequestActionAsync(job.Id, RequestedAction.Stop, ct);
        }

        await AddEventAsync(job.Id, EventLevel.Info, "Stop requested.", ct);
        await _audit.LogAsync("job.stop_requested", "ResearchJob", job.Id.ToString(), project.Id, ct: ct);
        return Result.Success();
    }

    public async Task<Result> RetryFailedAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        var resetCount = await _sources.ResetFailedForRetryAsync(job.Id, ct);
        if (resetCount == 0)
            return Result.Failure(ErrorCodes.InvalidState, "No failed sources to retry.");

        job.Status = ResearchJobStatus.Queued;
        job.RequestedAction = RequestedAction.None;
        job.OwnerInstanceId = null;
        job.LeaseExpiresAt = null;
        job.CompletedAt = null;
        job.StopReason = null;
        job.LastError = null;
        job.RetryCount++;
        _jobs.Update(job);
        await _uow.SaveChangesAsync(ct);

        await AddEventAsync(job.Id, EventLevel.Info, $"Reset {resetCount} failed source(s) for retry.", ct);
        await _audit.LogAsync("job.retry_failed", "ResearchJob", job.Id.ToString(), project.Id, new { resetCount }, ct);
        await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, null, null, _clock.UtcNow), ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);
        return Result.Success();
    }

    public async Task<Result> ContinueAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        if (!ResearchJobStateMachine.CanTransition(job.Status, ResearchJobStatus.Queued))
            return Result.Failure(ErrorCodes.InvalidState, $"Cannot continue job in status {job.Status}.");

        job.Status = ResearchJobStatus.Queued;
        job.RequestedAction = RequestedAction.None;
        job.OwnerInstanceId = null;
        job.LeaseExpiresAt = null;
        job.CompletedAt = null;
        job.StopReason = null;
        job.ElapsedSeconds = 0;
        _jobs.Update(job);
        await _uow.SaveChangesAsync(ct);

        await AddEventAsync(job.Id, EventLevel.Info, "Job continued and re-queued.", ct);
        await _audit.LogAsync("job.continued", "ResearchJob", job.Id.ToString(), project.Id, ct: ct);
        await _notifier.StatusAsync(new JobStatusDto(job.Id, job.ProjectId, job.Status, null, null, _clock.UtcNow), ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);
        return Result.Success();
    }

    public async Task<Result> DeleteAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var (job, project) = jobResult.Value!;
        if (job.Status == ResearchJobStatus.Running)
            return Result.Failure(ErrorCodes.InvalidState, "Önce çalışan araştırmayı durdurun.");

        var name = job.Name;
        await _jobs.DeleteByIdAsync(job.Id, ct);
        await _audit.LogAsync("job.deleted", "ResearchJob", jobId.ToString(), project.Id, new { name }, ct);
        await _notifier.DashboardChangedAsync(project.OwnerId, ct);
        return Result.Success();
    }

    public async Task<Result<JobProgressDto>> GetProgressAsync(Guid jobId, CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result<JobProgressDto>.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        return Result<JobProgressDto>.Success(ServiceHelpers.ToProgressDto(jobResult.Value!.Job, _clock.UtcNow));
    }

    public async Task<Result<IReadOnlyList<JobEventDto>>> ListEventsAsync(
        Guid jobId,
        DateTimeOffset? after = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result<IReadOnlyList<JobEventDto>>.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var events = await _events.ListByJobAsync(jobId, after, limit, ct);
        var dtos = events.Select(e => new JobEventDto(e.Id, e.JobId, e.Timestamp, e.Level, e.Message, e.Url)).ToList();
        return Result<IReadOnlyList<JobEventDto>>.Success(dtos);
    }

    public async Task<Result<IReadOnlyList<SourceItemDto>>> ListSourcesAsync(
        Guid jobId,
        SourceStatus? status = null,
        int page = 1,
        int pageSize = 100,
        CancellationToken ct = default)
    {
        var jobResult = await RequireOwnedJobAsync(jobId, ct);
        if (jobResult.IsFailure)
            return Result<IReadOnlyList<SourceItemDto>>.Failure(jobResult.ErrorCode!, jobResult.ErrorMessage!);

        var sources = await _sources.ListByJobAsync(jobId, status, page, pageSize, ct);
        var dtos = new List<SourceItemDto>(sources.Count);
        foreach (var s in sources)
        {
            var latestFetch = await _sources.GetLatestFetchAsync(s.Id, ct);
            dtos.Add(new SourceItemDto(
                s.Id,
                s.JobId,
                s.Url,
                s.Domain,
                s.DiscoveryMethod,
                s.Depth,
                s.Status,
                s.Attempts,
                s.DocumentKind,
                s.Title,
                s.LastError,
                s.RecordCount,
                latestFetch?.Id,
                latestFetch?.HttpStatus,
                latestFetch?.ByteSize,
                s.ProcessingStage,
                s.CollectionMode,
                s.DownloadMode,
                s.SplitHint,
                s.ExpectedRowCount,
                s.VerifiedRowCount,
                s.MalformedRowCount,
                s.License,
                s.OriginalFileName,
                latestFetch?.ReusedCachedFile ?? false,
                latestFetch?.Sha256));
        }

        return Result<IReadOnlyList<SourceItemDto>>.Success(dtos);
    }

    private async Task<Result<(ResearchJob Job, Project Project)>> RequireOwnedJobAsync(Guid jobId, CancellationToken ct)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<(ResearchJob, Project)>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var job = await _jobs.GetByIdAsync(jobId, ct);
        if (job is null)
            return Result<(ResearchJob, Project)>.Failure(ErrorCodes.NotFound, "Research job not found.");

        var project = job.Project ?? await _projects.GetByIdAsync(job.ProjectId, ct);
        if (project is null)
            return Result<(ResearchJob, Project)>.Failure(ErrorCodes.NotFound, "Project not found.");

        if (project.OwnerId != userResult.Value && !_currentUser.IsAdmin)
            return Result<(ResearchJob, Project)>.Failure(ErrorCodes.Forbidden, "You do not have access to this job.");

        return Result<(ResearchJob, Project)>.Success((job, project));
    }

    private async Task AddEventAsync(Guid jobId, EventLevel level, string message, CancellationToken ct)
    {
        var evt = new JobEvent
        {
            JobId = jobId,
            Timestamp = _clock.UtcNow,
            Level = level,
            Message = message
        };
        await _events.AddAsync(evt, ct);
        await _uow.SaveChangesAsync(ct);
        await _notifier.EventAsync(new JobEventDto(evt.Id, evt.JobId, evt.Timestamp, evt.Level, evt.Message, evt.Url), ct);
    }
}
