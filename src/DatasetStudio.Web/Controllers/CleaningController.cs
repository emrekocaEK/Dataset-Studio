using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class CleaningController : Controller
{
    private readonly IProjectService _projectService;
    private readonly ICleaningService _cleaningService;
    private readonly ISplitService _splitService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public CleaningController(
        IProjectService projectService,
        ICleaningService cleaningService,
        ISplitService splitService,
        IStringLocalizer<SharedResource> localizer)
    {
        _projectService = projectService;
        _cleaningService = cleaningService;
        _splitService = splitService;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(Guid? projectId, CancellationToken ct)
    {
        var model = new CleaningIndexViewModel();
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);
        if (projectsResult.IsFailure)
        {
            model.ErrorMessage = projectsResult.ErrorMessage ?? _localizer["cleaning.error.loadFailed"].Value;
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
        model.RecordCount = selected.RecordCount;

        var detailResult = await _projectService.GetDetailAsync(selected.Id, ct);
        if (detailResult.IsSuccess && detailResult.Value is not null)
        {
            model.Columns = detailResult.Value.Columns;
            model.RecordCount = detailResult.Value.RecordCount;
        }
        else if (detailResult.IsFailure)
        {
            model.ErrorMessage = detailResult.ErrorMessage ?? _localizer["cleaning.error.loadFailed"].Value;
        }

        var runsResult = await _cleaningService.ListRunsAsync(selected.Id, ct);
        if (runsResult.IsSuccess && runsResult.Value is not null)
        {
            model.Runs = runsResult.Value;
        }

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Preview([FromBody] CleaningPipelineRequest request, CancellationToken ct)
    {
        if (request is null || request.ProjectId == Guid.Empty)
        {
            return BadRequest(new { ok = false, message = _localizer["cleaning.error.requestFailed"].Value });
        }

        var result = await _cleaningService.PreviewAsync(request.ProjectId, request.Steps ?? [], limit: 200, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["cleaning.error.requestFailed"].Value,
                errors = result.ValidationErrors
            });
        }

        return Ok(new { ok = true, result = result.Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Apply([FromBody] CleaningPipelineRequest request, CancellationToken ct)
    {
        if (request is null || request.ProjectId == Guid.Empty)
        {
            return BadRequest(new { ok = false, message = _localizer["cleaning.error.requestFailed"].Value });
        }

        var result = await _cleaningService.ApplyAsync(request.ProjectId, request.Steps ?? [], request.CreateVersionFirst, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["cleaning.error.requestFailed"].Value,
                errors = result.ValidationErrors
            });
        }

        var runsResult = await _cleaningService.ListRunsAsync(request.ProjectId, ct);
        var runs = runsResult.IsSuccess && runsResult.Value is not null
            ? runsResult.Value.Select(r => new
            {
                r.Id,
                kind = r.Kind.ToString(),
                r.InputCount,
                r.OutputCount,
                r.RemovedCount,
                r.ModifiedCount,
                r.VersionBeforeId,
                r.CreatedAt
            }).ToList()
            : null;

        return Ok(new { ok = true, result = result.Value, runs });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Split([FromBody] SplitRequest request, CancellationToken ct)
    {
        if (request is null || request.ProjectId == Guid.Empty)
        {
            return BadRequest(new { ok = false, message = _localizer["cleaning.error.requestFailed"].Value });
        }

        var result = await _splitService.SplitAsync(request, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["cleaning.error.requestFailed"].Value,
                errors = result.ValidationErrors
            });
        }

        var runsResult = await _cleaningService.ListRunsAsync(request.ProjectId, ct);
        var runs = runsResult.IsSuccess && runsResult.Value is not null
            ? runsResult.Value.Select(r => new
            {
                r.Id,
                kind = r.Kind.ToString(),
                r.InputCount,
                r.OutputCount,
                r.RemovedCount,
                r.ModifiedCount,
                r.VersionBeforeId,
                r.CreatedAt
            }).ToList()
            : null;

        return Ok(new { ok = true, result = result.Value, runs });
    }
}
