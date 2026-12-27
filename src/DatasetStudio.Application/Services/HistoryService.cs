using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Application.Services;

public sealed class HistoryService : IHistoryService
{
    private readonly IAuditLogRepository _auditLogs;
    private readonly IApiUsageRepository _apiUsage;
    private readonly ICurrentUser _currentUser;

    public HistoryService(
        IAuditLogRepository auditLogs,
        IApiUsageRepository apiUsage,
        ICurrentUser currentUser)
    {
        _auditLogs = auditLogs;
        _apiUsage = apiUsage;
        _currentUser = currentUser;
    }

    public async Task<Result<PagedResult<AuditLogDto>>> QueryAuditLogsAsync(
        AuditLogQuery query,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<PagedResult<AuditLogDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var scopedQuery = new AuditLogQuery
        {
            UserId = _currentUser.IsAdmin ? query.UserId : userResult.Value,
            ProjectId = query.ProjectId,
            Action = query.Action,
            EntityType = query.EntityType,
            From = query.From,
            To = query.To,
            Page = Math.Max(1, query.Page),
            PageSize = Math.Clamp(query.PageSize, 1, 200)
        };

        var paged = await _auditLogs.QueryAsync(scopedQuery, ct);
        return Result<PagedResult<AuditLogDto>>.Success(new PagedResult<AuditLogDto>
        {
            Items = paged.Items.Select(ServiceHelpers.ToAuditDto).ToList(),
            TotalCount = paged.TotalCount,
            Page = paged.Page,
            PageSize = paged.PageSize
        });
    }

    public async Task<Result<(IReadOnlyList<ApiUsageSummaryDto> Summary, IReadOnlyList<ApiUsageItemDto> Items)>> GetApiUsageAsync(
        int days = 30,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<(IReadOnlyList<ApiUsageSummaryDto>, IReadOnlyList<ApiUsageItemDto>)>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        Guid? userFilter = _currentUser.IsAdmin ? null : userResult.Value;
        var entries = await _apiUsage.ListRecentAsync(userFilter, Math.Clamp(days, 1, 365), 200, ct);

        var summary = entries
            .GroupBy(e => e.Provider)
            .Select(g => new ApiUsageSummaryDto(
                g.Key,
                g.Count(),
                g.Count(x => x.Success),
                g.Sum(x => x.InputTokens),
                g.Sum(x => x.OutputTokens),
                g.Sum(x => x.Credits)))
            .OrderBy(s => s.Provider)
            .ToList();

        var items = entries.Select(e => new ApiUsageItemDto(
            e.Id,
            e.Provider,
            e.Operation,
            e.ProjectId,
            e.JobId,
            e.InputTokens,
            e.OutputTokens,
            e.Credits,
            e.Success,
            e.DurationMs,
            e.Error,
            e.Timestamp)).ToList();

        return Result<(IReadOnlyList<ApiUsageSummaryDto>, IReadOnlyList<ApiUsageItemDto>)>.Success((summary, items));
    }
}
