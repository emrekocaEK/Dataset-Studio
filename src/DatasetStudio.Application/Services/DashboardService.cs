using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Services;

public sealed class DashboardService : IDashboardService
{
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly IDatasetRecordRepository _records;
    private readonly IResearchJobRepository _jobs;
    private readonly ISourceRepository _sources;
    private readonly IDatasetVersionRepository _versions;
    private readonly IAuditLogRepository _auditLogs;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;

    public DashboardService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        IResearchJobRepository jobs,
        ISourceRepository sources,
        IDatasetVersionRepository versions,
        IAuditLogRepository auditLogs,
        ICurrentUser currentUser,
        IClock clock)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
        _jobs = jobs;
        _sources = sources;
        _versions = versions;
        _auditLogs = auditLogs;
        _currentUser = currentUser;
        _clock = clock;
    }

    public async Task<Result<DashboardDto>> GetDashboardAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<DashboardDto>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        Guid? ownerFilter = _currentUser.IsAdmin ? null : userResult.Value;
        const int days = 14;

        var completedSources = await _sources.ListCompletedDatasetsAsync(ownerFilter, projectId: null, ct);
        var projects = await _projects.ListAsync(ownerFilter, includeArchived: false, ct: ct);

        // Count ACTUAL collected/added dataset tables (e.g. 3 collected datasets under 1 project => 3, NOT 1!)
        var totalRecords = await _records.CountAsync(ownerFilter, ct: ct);
        var totalDatasets = completedSources.Count;
        var runningJobs = await _jobs.CountByStatusAsync(ownerFilter, ResearchJobStatus.Running, ct);
        // Source count & distributions reflect ONLY the added dataset tables (never skipped/failed/unadded URLs!)
        var totalSources = completedSources.Count;

        var recByDayRaw = await _records.CountByDayAsync(ownerFilter, days, ct);
        var allRecentJobs = await _jobs.ListAsync(ownerFilter, limit: 500, ct: ct);

        var today = DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime);
        var startDay = today.AddDays(-(days - 1));

        var jobsByDayMap = allRecentJobs
            .Select(j => DateOnly.FromDateTime(j.CreatedAt.UtcDateTime))
            .Where(d => d >= startDay && d <= today)
            .GroupBy(d => d)
            .ToDictionary(g => g.Key, g => g.Count());

        var recordsByDay = new List<DailyCountDto>(days);
        var jobsByDay = new List<DailyCountDto>(days);
        for (var i = 0; i < days; i++)
        {
            var d = startDay.AddDays(i);
            var key = d.ToString("yyyy-MM-dd");
            recordsByDay.Add(new DailyCountDto(key, recByDayRaw.TryGetValue(d, out var rc) ? rc : 0));
            jobsByDay.Add(new DailyCountDto(key, jobsByDayMap.TryGetValue(d, out var jc) ? jc : 0));
        }

        var byMethod = completedSources
            .GroupBy(s => s.DiscoveryMethod.ToString())
            .ToDictionary(g => g.Key, g => g.Count());
        var byFormat = completedSources
            .GroupBy(s => s.DocumentKind.ToString())
            .ToDictionary(g => g.Key, g => g.Count());

        var recentCollected = completedSources
            .Take(10)
            .Select(s => new CollectedDatasetBriefDto(
                s.Id,
                s.ProjectId,
                s.Project?.Name ?? "Project",
                string.IsNullOrWhiteSpace(s.Title)
                    ? (!string.IsNullOrWhiteSpace(s.OriginalFileName) ? Path.GetFileNameWithoutExtension(s.OriginalFileName) : s.Domain)
                    : s.Title!,
                s.Url,
                s.Domain,
                s.DiscoveryMethod.ToString(),
                s.DocumentKind.ToString().ToUpperInvariant(),
                s.RecordCount,
                s.CreatedAt))
            .ToList();

        var recentLogs = (await _auditLogs.ListRecentAsync(ownerFilter, 10, ct))
            .Select(ServiceHelpers.ToAuditDto)
            .ToList();

        var activeJobs = allRecentJobs
            .Where(j => j.Status is ResearchJobStatus.Running or ResearchJobStatus.Queued)
            .OrderByDescending(j => j.Status == ResearchJobStatus.Running)
            .ThenByDescending(j => j.CreatedAt)
            .Take(10)
            .Select(j => ServiceHelpers.ToSummaryDto(j, j.Project?.Name ?? "Project"))
            .ToList();

        var recentProjects = new List<ProjectSummaryDto>();
        foreach (var p in projects.OrderByDescending(p => p.UpdatedAt).Take(6))
        {
            var recCount = await _records.CountAsync(projectId: p.Id, ct: ct);
            var jobCount = allRecentJobs.Count(j => j.ProjectId == p.Id);
            var verCount = (await _versions.ListByProjectAsync(p.Id, ct)).Count;
            var schema = p.CurrentSchemaId.HasValue
                ? await _schemas.GetByIdAsync(p.CurrentSchemaId.Value, ct)
                : await _schemas.GetLatestAsync(p.Id, ct);

            recentProjects.Add(new ProjectSummaryDto(
                p.Id,
                p.Name,
                p.Description,
                p.Topic,
                p.OwnerId,
                p.IsArchived,
                p.CreatedAt,
                p.UpdatedAt,
                recCount,
                jobCount,
                verCount,
                schema?.GetColumns().Count ?? 0));
        }

        return Result<DashboardDto>.Success(new DashboardDto(
            totalDatasets,
            totalRecords,
            runningJobs,
            totalSources,
            recordsByDay,
            jobsByDay,
            byMethod,
            byFormat,
            recentLogs,
            activeJobs,
            recentProjects,
            recentCollected));
    }
}
