using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
[Route("ResearchJobs")]
public sealed class ResearchJobsController : Controller
{
    private readonly IResearchJobService _jobService;
    private readonly IProjectService _projectService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public ResearchJobsController(
        IResearchJobService jobService,
        IProjectService projectService,
        IStringLocalizer<SharedResource> localizer)
    {
        _jobService = jobService;
        _projectService = projectService;
        _localizer = localizer;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(
        [FromQuery] ResearchJobStatus? status = null,
        [FromQuery] Guid? projectId = null,
        CancellationToken ct = default)
    {
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);
        var projects = projectsResult.IsSuccess && projectsResult.Value is not null
            ? projectsResult.Value
            : [];

        // Load all jobs for the project scope so tab counts stay accurate.
        var jobsResult = await _jobService.ListAsync(projectId, status: null, ct: ct);
        if (jobsResult.IsFailure)
        {
            return View(new ResearchJobsIndexViewModel
            {
                Projects = projects,
                SelectedStatus = status,
                SelectedProjectId = projectId,
                ErrorMessage = jobsResult.ErrorMessage ?? _localizer["research.loadError"].Value
            });
        }

        var allJobs = jobsResult.Value ?? [];
        var filteredJobs = status.HasValue
            ? allJobs.Where(j => j.Status == status.Value).ToList()
            : allJobs;

        var model = new ResearchJobsIndexViewModel
        {
            Jobs = filteredJobs,
            Projects = projects,
            SelectedStatus = status,
            SelectedProjectId = projectId,
            TotalCount = allJobs.Count,
            RunningCount = allJobs.Count(j => j.Status == ResearchJobStatus.Running),
            QueuedCount = allJobs.Count(j => j.Status == ResearchJobStatus.Queued),
            PausedCount = allJobs.Count(j => j.Status == ResearchJobStatus.Paused),
            CompletedCount = allJobs.Count(j => j.Status == ResearchJobStatus.Completed),
            StoppedCount = allJobs.Count(j => j.Status == ResearchJobStatus.Stopped),
            FailedCount = allJobs.Count(j => j.Status == ResearchJobStatus.Failed)
        };

        return View(model);
    }

    [HttpGet("Details/{id:guid}")]
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct = default)
    {
        var jobResult = await _jobService.GetAsync(id, ct);
        if (jobResult.IsFailure)
        {
            Response.StatusCode = MapFailureStatusCode(jobResult.ErrorCode);
            return View("Details", new ResearchJobDetailsViewModel
            {
                ErrorMessage = jobResult.ErrorMessage ?? _localizer["research.notFound"].Value
            });
        }

        var eventsResult = await _jobService.ListEventsAsync(id, after: null, limit: 200, ct: ct);
        var sourcesResult = await _jobService.ListSourcesAsync(id, status: null, page: 1, pageSize: 100, ct: ct);

        var model = new ResearchJobDetailsViewModel
        {
            Job = jobResult.Value,
            InitialEvents = eventsResult.IsSuccess && eventsResult.Value is not null ? eventsResult.Value : [],
            InitialSources = sourcesResult.IsSuccess && sourcesResult.Value is not null ? sourcesResult.Value : []
        };

        return View("Details", model);
    }

    [HttpPost("Pause/{id:guid}")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Pause(Guid id, [FromForm] string? returnUrl = null, CancellationToken ct = default) =>
        ExecuteActionAsync(id, _jobService.PauseAsync, "research.action.pausedSuccess", returnUrl, ct);

    [HttpPost("Resume/{id:guid}")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Resume(Guid id, [FromForm] string? returnUrl = null, CancellationToken ct = default) =>
        ExecuteActionAsync(id, _jobService.ResumeAsync, "research.action.resumedSuccess", returnUrl, ct);

    [HttpPost("Stop/{id:guid}")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Stop(Guid id, [FromForm] string? returnUrl = null, CancellationToken ct = default) =>
        ExecuteActionAsync(id, _jobService.StopAsync, "research.action.stoppedSuccess", returnUrl, ct);

    [HttpPost("Retry/{id:guid}")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Retry(Guid id, [FromForm] string? returnUrl = null, CancellationToken ct = default) =>
        ExecuteActionAsync(id, _jobService.RetryFailedAsync, "research.action.retriedSuccess", returnUrl, ct);

    [HttpPost("Continue/{id:guid}")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Continue(Guid id, [FromForm] string? returnUrl = null, CancellationToken ct = default) =>
        ExecuteActionAsync(id, _jobService.ContinueAsync, "research.action.continuedSuccess", returnUrl, ct);

    [HttpPost("Delete/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var isAjax = string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
        var result = await _jobService.DeleteAsync(id, ct);
        if (result.IsFailure)
        {
            if (isAjax)
                return StatusCode(MapFailureStatusCode(result.ErrorCode), new { ok = false, message = result.ErrorMessage });
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Index));
        }

        TempData["Success"] = _localizer["research.action.deletedSuccess"].Value;
        if (isAjax)
            return Ok(new { ok = true, redirectUrl = Url.Action(nameof(Index)) ?? "/ResearchJobs" });
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("Progress/{id:guid}")]
    public async Task<IActionResult> Progress(Guid id, CancellationToken ct = default)
    {
        var result = await _jobService.GetProgressAsync(id, ct);
        if (result.IsFailure)
        {
            return StatusCode(MapFailureStatusCode(result.ErrorCode), new
            {
                ok = false,
                error = result.ErrorCode,
                message = result.ErrorMessage ?? _localizer["research.notFound"].Value
            });
        }

        return Ok(result.Value);
    }

    [HttpGet("Events/{id:guid}")]
    public async Task<IActionResult> Events(
        Guid id,
        [FromQuery] DateTimeOffset? after = null,
        [FromQuery] int limit = 200,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var result = await _jobService.ListEventsAsync(id, after, safeLimit, ct);
        if (result.IsFailure)
        {
            return StatusCode(MapFailureStatusCode(result.ErrorCode), new
            {
                ok = false,
                error = result.ErrorCode,
                message = result.ErrorMessage ?? _localizer["research.notFound"].Value
            });
        }

        return Ok(result.Value ?? []);
    }

    [HttpGet("Sources/{id:guid}")]
    public async Task<IActionResult> Sources(
        Guid id,
        [FromQuery] SourceStatus? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safePageSize = Math.Clamp(pageSize, 1, 200);
        var result = await _jobService.ListSourcesAsync(id, status, safePage, safePageSize, ct);
        if (result.IsFailure)
        {
            return StatusCode(MapFailureStatusCode(result.ErrorCode), new
            {
                ok = false,
                error = result.ErrorCode,
                message = result.ErrorMessage ?? _localizer["research.notFound"].Value
            });
        }

        return Ok(result.Value ?? []);
    }

    private async Task<IActionResult> ExecuteActionAsync(
        Guid id,
        Func<Guid, CancellationToken, Task<Result>> action,
        string successKey,
        string? returnUrl,
        CancellationToken ct)
    {
        var result = await action(id, ct);
        var isAjax = IsAjaxRequest();

        if (result.IsFailure)
        {
            var errMsg = result.ErrorMessage ?? _localizer["research.action.failed"].Value;
            if (isAjax)
            {
                return StatusCode(MapFailureStatusCode(result.ErrorCode), new
                {
                    ok = false,
                    error = result.ErrorCode,
                    message = errMsg
                });
            }

            TempData["Error"] = errMsg;
            return RedirectAfterAction(id, returnUrl);
        }

        var okMsg = _localizer[successKey].Value;
        if (isAjax)
        {
            var updated = await _jobService.GetProgressAsync(id, ct);
            return Ok(new
            {
                ok = true,
                message = okMsg,
                progress = updated.IsSuccess ? updated.Value : null
            });
        }

        TempData["Success"] = okMsg;
        return RedirectAfterAction(id, returnUrl);
    }

    private IActionResult RedirectAfterAction(Guid id, string? returnUrl)
    {
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    private bool IsAjaxRequest()
    {
        if (string.Equals(Request.Headers.XRequestedWith, "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = Request.Headers.Accept.ToString();
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
               && !accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    private static int MapFailureStatusCode(string? errorCode) => errorCode switch
    {
        ErrorCodes.NotFound => StatusCodes.Status404NotFound,
        ErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
        ErrorCodes.Conflict => StatusCodes.Status409Conflict,
        ErrorCodes.InvalidState => StatusCodes.Status409Conflict,
        ErrorCodes.ValidationError => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status400BadRequest
    };
}
