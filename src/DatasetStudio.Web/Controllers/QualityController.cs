using DatasetStudio.Application.Abstractions;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class QualityController : Controller
{
    private readonly IProjectService _projectService;
    private readonly IQualityService _qualityService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public QualityController(
        IProjectService projectService,
        IQualityService qualityService,
        IStringLocalizer<SharedResource> localizer)
    {
        _projectService = projectService;
        _qualityService = qualityService;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(Guid? projectId, CancellationToken ct)
    {
        var model = new QualityIndexViewModel();
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);
        if (projectsResult.IsFailure)
        {
            model.ErrorMessage = projectsResult.ErrorMessage ?? _localizer["quality.error.loadFailed"].Value;
            return View(model);
        }

        model.Projects = projectsResult.Value ?? [];
        if (model.Projects.Count == 0)
        {
            return View(model);
        }

        var selected = projectId.HasValue
            ? model.Projects.FirstOrDefault(p => p.Id == projectId.Value) ?? model.Projects[0]
            : model.Projects[0];

        model.SelectedProjectId = selected.Id;
        model.SelectedProjectName = selected.Name;
        model.SelectedProjectTopic = selected.Topic;
        model.RecordCount = selected.RecordCount;

        var suitResult = await _qualityService.GetProjectSuitabilityAsync(selected.Id, forceRecompute: false, ct);
        if (suitResult.IsSuccess && suitResult.Value is not null)
        {
            model.CollectedDatasets = suitResult.Value;
        }

        var reportsResult = await _qualityService.ListReportsAsync(selected.Id, ct);
        if (reportsResult.IsSuccess && reportsResult.Value is not null)
        {
            model.Reports = reportsResult.Value;
            model.LatestReport = model.Reports.FirstOrDefault();
        }
        else if (reportsResult.IsFailure)
        {
            model.ErrorMessage = reportsResult.ErrorMessage ?? _localizer["quality.error.loadFailed"].Value;
        }

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RefreshSuitability(Guid projectId, CancellationToken ct)
    {
        if (projectId == Guid.Empty)
            return RedirectToAction(nameof(Index));

        var result = await _qualityService.GetProjectSuitabilityAsync(projectId, forceRecompute: true, ct);
        if (result.IsFailure)
            TempData["Error"] = result.ErrorMessage ?? _localizer["quality.error.generateFailed"].Value;
        else
            TempData["Success"] = "Veri seti uygunluk ve ML/DL model analizleri güncellendi.";

        return RedirectToAction(nameof(Index), new { projectId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Generate(Guid projectId, CancellationToken ct)
    {
        var isAjax = string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
            || (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase));

        if (projectId == Guid.Empty)
        {
            var err = _localizer["quality.error.generateFailed"].Value;
            if (isAjax) return BadRequest(new { ok = false, message = err });
            TempData["Error"] = err;
            return RedirectToAction(nameof(Index));
        }

        var result = await _qualityService.GenerateReportAsync(projectId, ct);
        if (result.IsFailure || result.Value is null)
        {
            var err = result.ErrorMessage ?? _localizer["quality.error.generateFailed"].Value;
            if (isAjax) return BadRequest(new { ok = false, message = err });
            TempData["Error"] = err;
            return RedirectToAction(nameof(Index), new { projectId });
        }

        var redirectUrl = Url.Action(nameof(Report), new { id = result.Value.Id });
        if (isAjax)
        {
            return Ok(new { ok = true, reportId = result.Value.Id, redirectUrl });
        }

        return RedirectToAction(nameof(Report), new { id = result.Value.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Report(Guid id, CancellationToken ct)
    {
        var model = new QualityReportViewModel { ShowBackLink = true };
        var result = await _qualityService.GetReportAsync(id, ct);
        if (result.IsFailure || result.Value is null)
        {
            model.ErrorMessage = result.ErrorMessage ?? _localizer["quality.error.notFound"].Value;
            return View(model);
        }

        model.Report = result.Value;
        model.ProjectId = result.Value.ProjectId;

        var projResult = await _projectService.GetDetailAsync(result.Value.ProjectId, ct);
        if (projResult.IsSuccess && projResult.Value is not null)
        {
            model.ProjectName = projResult.Value.Name;
        }

        return View(model);
    }
}
