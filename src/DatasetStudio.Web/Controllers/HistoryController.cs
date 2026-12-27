using DatasetStudio.Application.Abstractions;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class HistoryController : Controller
{
    private static readonly string[] DefaultActions =
    [
        "project.created",
        "project.updated",
        "project.deleted",
        "schema.updated",
        "job.created",
        "job.paused",
        "job.resumed",
        "job.stopped",
        "dataset.cleaned",
        "dataset.split",
        "quality.generated",
        "export.created",
        "version.created",
        "version.restored",
        "settings.api_key_saved",
        "settings.api_key_removed",
        "settings.defaults_saved"
    ];

    private static readonly string[] DefaultEntityTypes =
    [
        "Project",
        "ResearchJob",
        "DatasetRecord",
        "QualityReport",
        "DatasetVersion",
        "DatasetExport",
        "ProviderCredential",
        "AppSetting"
    ];

    private readonly IProjectService _projectService;
    private readonly IHistoryService _historyService;
    private readonly ICurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public HistoryController(
        IProjectService projectService,
        IHistoryService historyService,
        ICurrentUser currentUser,
        IStringLocalizer<SharedResource> localizer)
    {
        _projectService = projectService;
        _historyService = historyService;
        _currentUser = currentUser;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string? tab,
        Guid? userId,
        Guid? projectId,
        string? actionFilter,
        string? entityType,
        DateTime? from,
        DateTime? to,
        int page = 1,
        int pageSize = 25,
        int days = 30,
        CancellationToken ct = default)
    {
        var activeTab = string.Equals(tab, "api", StringComparison.OrdinalIgnoreCase) ? "api" : "audit";
        var normalizedDays = days is 7 or 30 or 90 ? days : 30;
        var normalizedPage = Math.Max(1, page);
        var normalizedPageSize = Math.Clamp(pageSize, 10, 100);

        var model = new HistoryIndexViewModel
        {
            ActiveTab = activeTab,
            IsAdmin = _currentUser.IsAdmin,
            ApiDays = normalizedDays,
            KnownActions = DefaultActions,
            KnownEntityTypes = DefaultEntityTypes,
            Filter = new AuditFilterViewModel
            {
                UserId = _currentUser.IsAdmin ? userId : null,
                ProjectId = projectId,
                ActionFilter = actionFilter?.Trim(),
                EntityType = entityType?.Trim(),
                From = from,
                To = to,
                Page = normalizedPage,
                PageSize = normalizedPageSize
            }
        };

        var projectsResult = await _projectService.ListAsync(includeArchived: true, ct: ct);
        if (projectsResult.IsSuccess && projectsResult.Value is not null)
        {
            model.Projects = projectsResult.Value;
        }

        var query = new AuditLogQuery
        {
            UserId = model.Filter.UserId,
            ProjectId = model.Filter.ProjectId,
            Action = string.IsNullOrWhiteSpace(model.Filter.ActionFilter) ? null : model.Filter.ActionFilter,
            EntityType = string.IsNullOrWhiteSpace(model.Filter.EntityType) ? null : model.Filter.EntityType,
            From = from.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(from.Value.Date, DateTimeKind.Utc)) : null,
            To = to.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(to.Value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc)) : null,
            Page = normalizedPage,
            PageSize = normalizedPageSize
        };

        var auditResult = await _historyService.QueryAuditLogsAsync(query, ct);
        if (auditResult.IsSuccess && auditResult.Value is not null)
        {
            model.AuditLogs = auditResult.Value;
        }
        else if (auditResult.IsFailure && activeTab == "audit")
        {
            model.ErrorMessage = auditResult.ErrorMessage ?? _localizer["history.error.loadFailed"].Value;
        }

        var usageResult = await _historyService.GetApiUsageAsync(normalizedDays, ct);
        if (usageResult.IsSuccess)
        {
            model.ApiSummary = usageResult.Value.Summary;
            model.ApiItems = usageResult.Value.Items;
        }
        else if (usageResult.IsFailure && activeTab == "api")
        {
            model.ErrorMessage = usageResult.ErrorMessage ?? _localizer["history.error.loadFailed"].Value;
        }

        return View(model);
    }
}
