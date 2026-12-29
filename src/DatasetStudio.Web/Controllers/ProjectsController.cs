using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class ProjectsController : Controller
{
    private readonly IProjectService _projectService;
    private readonly IResearchJobService _researchJobService;
    private readonly IDatasetService _datasetService;
    private readonly IVersionService _versionService;
    private readonly IExportService _exportService;
    private readonly IHistoryService _historyService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public ProjectsController(
        IProjectService projectService,
        IResearchJobService researchJobService,
        IDatasetService datasetService,
        IVersionService versionService,
        IExportService exportService,
        IHistoryService historyService,
        IStringLocalizer<SharedResource> localizer)
    {
        _projectService = projectService;
        _researchJobService = researchJobService;
        _datasetService = datasetService;
        _versionService = versionService;
        _exportService = exportService;
        _historyService = historyService;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? search = null, bool showArchived = false, bool create = false, CancellationToken ct = default)
    {
        var result = await _projectService.ListAsync(includeArchived: showArchived, search: search, ct: ct);
        var model = new ProjectsIndexViewModel
        {
            Search = search,
            ShowArchived = showArchived,
            OpenCreateModal = create,
            Projects = result.IsSuccess && result.Value is not null ? result.Value : [],
            ErrorMessage = result.IsFailure ? (result.ErrorMessage ?? _localizer["projects.error.load"].Value) : null
        };

        return View(model);
    }

    [HttpGet]
    public IActionResult Create()
    {
        return RedirectToAction(nameof(Index), new { create = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateProjectFormModel form, CancellationToken ct = default)
    {
        if (!ModelState.IsValid)
        {
            var firstError = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).FirstOrDefault();
            TempData["Error"] = firstError ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Index), new { create = true });
        }

        var columns = SchemaTemplates.Get(form.TemplateKey);
        var request = new CreateProjectRequest(form.Name, form.Description, form.Topic, columns);
        var result = await _projectService.CreateAsync(request, ct);

        if (result.IsFailure || result.Value is null)
        {
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Index), new { create = true });
        }

        TempData["Success"] = _localizer["projects.toast.created"].Value;
        return RedirectToAction(nameof(Details), new { id = result.Value.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Details(Guid id, string? tab = null, CancellationToken ct = default)
    {
        var allowedTabs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "overview", "schema", "jobs", "versions", "exports", "activity"
        };
        var activeTab = !string.IsNullOrWhiteSpace(tab) && allowedTabs.Contains(tab)
            ? tab.ToLowerInvariant()
            : "overview";

        var detailResult = await _projectService.GetDetailAsync(id, ct);
        if (detailResult.IsFailure || detailResult.Value is null)
        {
            if (detailResult.ErrorCode == ErrorCodes.NotFound)
            {
                return NotFound();
            }

            return View(new ProjectDetailsViewModel
            {
                ActiveTab = activeTab,
                ErrorMessage = detailResult.ErrorMessage ?? _localizer["projects.error.notFound"].Value
            });
        }

        var project = detailResult.Value;

        var collectedResult = await _datasetService.ListCollectedDatasetsAsync(id, ct);
        var jobsResult = await _researchJobService.ListAsync(projectId: id, ct: ct);
        var versionsResult = await _versionService.ListVersionsAsync(id, ct);
        var exportsResult = await _exportService.ListExportsAsync(id, ct);
        var activityResult = await _historyService.QueryAuditLogsAsync(new AuditLogQuery
        {
            ProjectId = id,
            Page = 1,
            PageSize = 50
        }, ct);

        var model = new ProjectDetailsViewModel
        {
            Project = project,
            ActiveTab = activeTab,
            CollectedDatasets = collectedResult.IsSuccess && collectedResult.Value is not null ? collectedResult.Value : [],
            Jobs = jobsResult.IsSuccess && jobsResult.Value is not null ? jobsResult.Value : [],
            Versions = versionsResult.IsSuccess && versionsResult.Value is not null ? versionsResult.Value : [],
            Exports = exportsResult.IsSuccess && exportsResult.Value is not null ? exportsResult.Value : [],
            Activity = activityResult.IsSuccess && activityResult.Value is not null ? activityResult.Value.Items : [],
            ColumnsJson = JsonSerializer.Serialize(project.Columns, ResearchOptions.JsonOptions),
            EditForm = new EditProjectFormModel
            {
                Name = project.Name,
                Description = project.Description,
                Topic = project.Topic,
                IsArchived = project.IsArchived
            }
        };

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, EditProjectFormModel form, CancellationToken ct = default)
    {
        if (!ModelState.IsValid)
        {
            var firstError = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).FirstOrDefault();
            TempData["Error"] = firstError ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        var request = new UpdateProjectRequest(form.Name, form.Description, form.Topic, form.IsArchived);
        var result = await _projectService.UpdateAsync(id, request, ct);

        if (result.IsFailure)
        {
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
        }
        else
        {
            TempData["Success"] = _localizer["projects.toast.updated"].Value;
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleArchive(Guid id, bool archive, string? returnTo = null, CancellationToken ct = default)
    {
        var detail = await _projectService.GetDetailAsync(id, ct);
        if (detail.IsFailure || detail.Value is null)
        {
            TempData["Error"] = detail.ErrorMessage ?? _localizer["projects.error.notFound"].Value;
            return RedirectToAction(nameof(Index));
        }

        var p = detail.Value;
        var update = await _projectService.UpdateAsync(id, new UpdateProjectRequest(p.Name, p.Description, p.Topic, archive), ct);
        if (update.IsFailure)
        {
            TempData["Error"] = update.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
        }
        else
        {
            TempData["Success"] = archive
                ? _localizer["projects.toast.archived"].Value
                : _localizer["projects.toast.restored"].Value;
        }

        if (string.Equals(returnTo, "details", StringComparison.OrdinalIgnoreCase))
        {
            return RedirectToAction(nameof(Details), new { id });
        }

        return RedirectToAction(nameof(Index), new { showArchived = !archive });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var result = await _projectService.DeleteAsync(id, ct);
        if (result.IsFailure)
        {
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        TempData["Success"] = _localizer["projects.toast.deleted"].Value;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSchema(Guid id, [FromBody] UpdateSchemaRequestModel? payload, CancellationToken ct = default)
    {
        if (payload?.Columns is null || payload.Columns.Count == 0)
        {
            return BadRequest(new { ok = false, message = _localizer["wizard.schema.errAtLeastOne"].Value });
        }

        var result = await _projectService.UpdateSchemaAsync(id, payload.Columns, ct);
        if (result.IsFailure || result.Value is null)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["projects.error.schemaSave"].Value,
                errors = result.ValidationErrors
            });
        }

        return Ok(new
        {
            ok = true,
            version = result.Value.Version,
            schemaId = result.Value.Id,
            message = _localizer["projects.toast.schemaSaved"].Value
        });
    }
}
