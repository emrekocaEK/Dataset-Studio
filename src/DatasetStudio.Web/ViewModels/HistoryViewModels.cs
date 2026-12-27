using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Web.ViewModels;

public sealed class HistoryIndexViewModel
{
    public string ActiveTab { get; set; } = "audit";
    public bool IsAdmin { get; set; }
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public AuditFilterViewModel Filter { get; set; } = new();
    public PagedResult<AuditLogDto> AuditLogs { get; set; } = new();
    public int ApiDays { get; set; } = 30;
    public IReadOnlyList<ApiUsageSummaryDto> ApiSummary { get; set; } = [];
    public IReadOnlyList<ApiUsageItemDto> ApiItems { get; set; } = [];
    public IReadOnlyList<string> KnownActions { get; set; } = [];
    public IReadOnlyList<string> KnownEntityTypes { get; set; } = [];
    public string? ErrorMessage { get; set; }
}

public sealed class AuditFilterViewModel
{
    public Guid? UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public string? ActionFilter { get; set; }
    public string? EntityType { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}
