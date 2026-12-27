using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class DiscoveryController : Controller
{
    private const long MaxSingleFileBytes = 100L * 1024 * 1024; // 100 MB
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csv", ".json", ".jsonl", ".xlsx", ".pdf", ".parquet"
    };

    private readonly IDiscoveryService _discoveryService;
    private readonly IProjectService _projectService;
    private readonly IResearchJobService _researchJobService;
    private readonly IImportService _importService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public DiscoveryController(
        IDiscoveryService discoveryService,
        IProjectService projectService,
        IResearchJobService researchJobService,
        IImportService importService,
        IStringLocalizer<SharedResource> localizer)
    {
        _discoveryService = discoveryService;
        _projectService = projectService;
        _researchJobService = researchJobService;
        _importService = importService;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? topic = null, Guid? projectId = null, CancellationToken ct = default)
    {
        var providersResult = await _discoveryService.GetSearchProviderStatusAsync(ct);
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);

        var model = new DiscoveryIndexViewModel
        {
            Providers = providersResult.IsSuccess && providersResult.Value is not null ? providersResult.Value : [],
            Projects = projectsResult.IsSuccess && projectsResult.Value is not null ? projectsResult.Value : [],
            InitialTopic = topic,
            InitialProjectId = projectId,
            ErrorMessage = providersResult.IsFailure ? providersResult.ErrorMessage : null
        };

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Search([FromBody] DiscoverySearchRequestModel? request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Topic))
        {
            return BadRequest(new { ok = false, message = _localizer["discovery.search.topicRequired"].Value });
        }

        var maxResults = Math.Clamp(request.MaxResults <= 0 ? 15 : request.MaxResults, 1, 50);
        var result = await _discoveryService.SearchAsync(request.Topic.Trim(), request.ProjectId, maxResults, ct);

        if (result.IsFailure || result.Value is null)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["discovery.search.error"].Value
            });
        }

        var discovery = result.Value;
        return Ok(new
        {
            ok = discovery.Success,
            providersUsed = discovery.ProvidersUsed.Select(p => p.ToString()).ToList(),
            warnings = discovery.Warnings,
            hits = discovery.Hits.Select(h => new
            {
                url = h.Url,
                title = h.Title,
                snippet = h.Snippet,
                score = Math.Round(h.Score, 2),
                provider = h.Provider.ToString()
            }).ToList()
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddToProject([FromBody] DiscoveryAddToProjectRequestModel? request, CancellationToken ct = default)
    {
        if (request is null || request.ProjectId == Guid.Empty)
        {
            return BadRequest(new { ok = false, message = _localizer["discovery.addModal.selectProject"].Value });
        }

        var validUrls = (request.Urls ?? [])
            .Select(u => u?.Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u) && Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            .Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validUrls.Count == 0)
        {
            return BadRequest(new { ok = false, message = _localizer["discovery.addModal.noSelection"].Value });
        }

        var jobName = string.IsNullOrWhiteSpace(request.JobName)
            ? $"Discovery ({validUrls.Count} sources)"
            : request.JobName.Trim();

        var options = new ResearchOptions
        {
            Urls = validUrls,
            AutoDiscover = false,
            MaxSources = Math.Max(validUrls.Count, 50),
            MaxDepth = 0,
            SameDomainOnly = true,
            UseAiExtraction = true
        };

        var createReq = new CreateResearchJobRequest(request.ProjectId, jobName, request.Topic, options);
        var result = await _researchJobService.CreateAndStartAsync(createReq, ct);

        if (result.IsFailure || result.Value is null)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value
            });
        }

        TempData["Success"] = _localizer["discovery.addModal.success"].Value;
        var redirectUrl = Url.Action("Details", "ResearchJobs", new { id = result.Value.Id }) ?? $"/ResearchJobs/Details/{result.Value.Id}";
        return Ok(new { ok = true, jobId = result.Value.Id, redirectUrl });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(105L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 105L * 1024 * 1024)]
    public async Task<IActionResult> Upload(DiscoveryUploadFormModel form, CancellationToken ct = default)
    {
        var isAjax = string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

        IActionResult Fail(string message)
        {
            if (isAjax)
            {
                return BadRequest(new { ok = false, message });
            }

            TempData["Error"] = message;
            return RedirectToAction(nameof(Index));
        }

        if (form.Files is null || form.Files.Count == 0)
        {
            return Fail(_localizer["discovery.upload.noFiles"].Value);
        }

        foreach (var file in form.Files)
        {
            var ext = Path.GetExtension(file.FileName);
            if (string.IsNullOrWhiteSpace(ext) || !AllowedExtensions.Contains(ext))
            {
                return Fail(_localizer["discovery.upload.invalidType"].Value);
            }

            if (file.Length <= 0 || file.Length > MaxSingleFileBytes)
            {
                return Fail(_localizer["discovery.upload.tooLarge"].Value);
            }
        }

        Guid targetProjectId;
        if (form.CreateNewProject)
        {
            if (string.IsNullOrWhiteSpace(form.NewProjectName))
            {
                return Fail(_localizer["discovery.upload.noProject"].Value);
            }

            var created = await _projectService.CreateAsync(new CreateProjectRequest(
                form.NewProjectName.Trim(),
                Description: null,
                Topic: form.NewProjectTopic?.Trim(),
                Columns: SchemaTemplates.Get("auto")), ct);

            if (created.IsFailure || created.Value is null)
            {
                return Fail(created.ErrorMessage ?? _localizer["common.unexpectedError"].Value);
            }

            targetProjectId = created.Value.Id;
        }
        else if (form.ProjectId.HasValue && form.ProjectId.Value != Guid.Empty)
        {
            targetProjectId = form.ProjectId.Value;
        }
        else
        {
            return Fail(_localizer["discovery.upload.noProject"].Value);
        }

        var streams = new List<Stream>(form.Files.Count);
        try
        {
            var items = new List<UploadedFileItem>(form.Files.Count);
            foreach (var file in form.Files)
            {
                var stream = file.OpenReadStream();
                streams.Add(stream);
                items.Add(new UploadedFileItem(file.FileName, file.ContentType, file.Length, stream));
            }

            var importResult = await _importService.CreateImportJobAsync(targetProjectId, items, ct);
            if (importResult.IsFailure || importResult.Value is null)
            {
                return Fail(importResult.ErrorMessage ?? _localizer["discovery.upload.error"].Value);
            }

            TempData["Success"] = _localizer["discovery.upload.success"].Value;
            var redirectUrl = Url.Action("Details", "ResearchJobs", new { id = importResult.Value.Id })
                ?? $"/ResearchJobs/Details/{importResult.Value.Id}";

            if (isAjax)
            {
                return Ok(new { ok = true, jobId = importResult.Value.Id, redirectUrl });
            }

            return Redirect(redirectUrl);
        }
        finally
        {
            foreach (var s in streams)
            {
                await s.DisposeAsync();
            }
        }
    }
}
