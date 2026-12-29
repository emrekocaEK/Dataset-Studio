using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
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
        ".csv", ".json", ".jsonl", ".xlsx", ".pdf", ".parquet", ".zip"
    };

    private readonly IDiscoveryService _discoveryService;
    private readonly IProjectService _projectService;
    private readonly IResearchJobService _researchJobService;
    private readonly IImportService _importService;
    private readonly ISourceRepository _sources;
    private readonly IUrlNormalizer _urlNormalizer;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public DiscoveryController(
        IDiscoveryService discoveryService,
        IProjectService projectService,
        IResearchJobService researchJobService,
        IImportService importService,
        ISourceRepository sources,
        IUrlNormalizer urlNormalizer,
        IStringLocalizer<SharedResource> localizer)
    {
        _discoveryService = discoveryService;
        _projectService = projectService;
        _researchJobService = researchJobService;
        _importService = importService;
        _sources = sources;
        _urlNormalizer = urlNormalizer;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? topic = null, Guid? projectId = null, string? tab = null, CancellationToken ct = default)
    {
        var providersResult = await _discoveryService.GetSearchProviderStatusAsync(ct);
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);
        var candidatesResult = await _discoveryService.ListCandidatesAsync(topic, projectId, ct);

        var normalizedTab = tab?.ToLowerInvariant() switch
        {
            "web" => "web",
            "files" => "files",
            _ => "datasets"
        };

        var model = new DiscoveryIndexViewModel
        {
            Providers = providersResult.IsSuccess && providersResult.Value is not null ? providersResult.Value : [],
            Projects = projectsResult.IsSuccess && projectsResult.Value is not null ? projectsResult.Value : [],
            InitialCandidates = candidatesResult.IsSuccess && candidatesResult.Value is not null ? candidatesResult.Value : [],
            InitialTopic = topic,
            InitialProjectId = projectId,
            InitialTab = normalizedTab,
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
            }).ToList(),
            candidates = discovery.Candidates
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SearchCatalog([FromBody] DiscoveryCatalogSearchRequestModel? request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Topic))
        {
            return BadRequest(new { ok = false, message = _localizer["discovery.search.topicRequired"].Value });
        }

        var reqCols = ParseColumnsList(request.RequestedColumnsText);
        var maxResults = Math.Clamp(request.MaxResults <= 0 ? 20 : request.MaxResults, 1, 50);

        var result = await _discoveryService.SearchCatalogAsync(request.Topic.Trim(), reqCols, request.ProjectId, maxResults, ct);
        if (result.IsFailure || result.Value is null)
        {
            return BadRequest(new { ok = false, message = result.ErrorMessage ?? _localizer["discovery.search.error"].Value });
        }

        return Ok(new { ok = true, candidates = result.Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PreviewCandidate([FromBody] DiscoveryPreviewRequestModel? request, CancellationToken ct = default)
    {
        if (request is null || request.CandidateId == Guid.Empty)
            return BadRequest(new { ok = false, message = _localizer["common.unexpectedError"].Value });

        var result = await _discoveryService.PreviewCandidateAsync(request.CandidateId, Math.Clamp(request.MaxRows <= 0 ? 100 : request.MaxRows, 1, 100), ct);
        if (result.IsFailure || result.Value is null)
            return BadRequest(new { ok = false, message = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value });

        return Ok(new { ok = true, preview = result.Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReviewCandidate([FromBody] DiscoveryReviewRequestModel? request, CancellationToken ct = default)
    {
        if (request is null || request.CandidateId == Guid.Empty)
            return BadRequest(new { ok = false, message = _localizer["common.unexpectedError"].Value });

        var result = await _discoveryService.ReviewCandidateAsync(request.CandidateId, request.Status, ct);
        if (result.IsFailure || result.Value is null)
            return BadRequest(new { ok = false, message = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value });

        return Ok(new { ok = true, candidate = result.Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DownloadCandidate([FromBody] StartCandidateDownloadRequest? request, CancellationToken ct = default)
    {
        if (request is null || request.CandidateId == Guid.Empty)
            return BadRequest(new { ok = false, message = _localizer["common.unexpectedError"].Value });

        var result = await _discoveryService.StartCandidateDownloadAsync(request, ct);
        if (result.IsFailure || result.Value is null)
            return BadRequest(new { ok = false, message = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value });

        return Ok(new { ok = true, result = result.Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartWebCollection([FromBody] DiscoveryWebCollectionRequestModel? request, CancellationToken ct = default)
    {
        if (request is null)
            return BadRequest(new { ok = false, message = _localizer["common.unexpectedError"].Value });

        var urls = (request.UrlsText ?? string.Empty)
            .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (urls.Count == 0 && string.IsNullOrWhiteSpace(request.Topic))
            return BadRequest(new { ok = false, message = _localizer["discovery.search.topicRequired"].Value });

        var colNames = ParseColumnsList(request.RequestedColumnsText);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columns = colNames.Select(raw =>
        {
            var id = ColumnNameSanitizer.ToIdentifier(raw, used);
            return new ColumnDefinition { Name = id, DisplayName = raw, DataType = ColumnDataType.Text };
        }).ToList();

        Guid targetProjectId;
        if (request.CreateNewProject || !request.ProjectId.HasValue || request.ProjectId.Value == Guid.Empty)
        {
            var projName = !string.IsNullOrWhiteSpace(request.NewProjectName)
                ? request.NewProjectName.Trim()
                : !string.IsNullOrWhiteSpace(request.Topic)
                    ? $"{request.Topic.Trim()[..Math.Min(request.Topic.Trim().Length, 60)]} (Web)"
                    : $"Web Collection {DateTime.Now:yyyy-MM-dd HH:mm}";

            var created = await _projectService.CreateAsync(new CreateProjectRequest(projName, "Web'den yeni veri toplama", request.Topic?.Trim(), columns), ct);
            if (created.IsFailure || created.Value is null)
                return BadRequest(new { ok = false, message = created.ErrorMessage ?? _localizer["common.unexpectedError"].Value });
            targetProjectId = created.Value.Id;
        }
        else
        {
            targetProjectId = request.ProjectId.Value;
        }

        var options = new ResearchOptions
        {
            Urls = urls,
            AutoDiscover = urls.Count == 0 && !string.IsNullOrWhiteSpace(request.Topic),
            AutoSchema = columns.Count == 0,
            CollectionMode = CollectionMode.WebCollection,
            MaxDepth = Math.Clamp(request.MaxDepth, 0, 2),
            MaxSources = Math.Clamp(request.MaxSources <= 0 ? 25 : request.MaxSources, 1, 500),
            SameDomainOnly = true,
            UseAiExtraction = request.UseAiExtraction,
            RespectRobotsTxt = true
        };

        var jobName = !string.IsNullOrWhiteSpace(request.Topic)
            ? $"Web: {request.Topic.Trim()[..Math.Min(request.Topic.Trim().Length, 60)]}"
            : $"Web Collection ({urls.Count} URL)";

        var jobRes = await _researchJobService.CreateAndStartAsync(new CreateResearchJobRequest(
            targetProjectId, jobName, request.Topic?.Trim(), options, columns.Count > 0 ? columns : null), ct);

        if (jobRes.IsFailure || jobRes.Value is null)
            return BadRequest(new { ok = false, message = jobRes.ErrorMessage ?? _localizer["common.unexpectedError"].Value });

        var redirectUrl = Url.Action("Details", "ResearchJobs", new { id = jobRes.Value.Id }) ?? $"/ResearchJobs/Details/{jobRes.Value.Id}";
        return Ok(new { ok = true, jobId = jobRes.Value.Id, redirectUrl });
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

        // Duplicate prevention: filter out URLs already added to this project
        var newUrls = new List<string>();
        var skippedExisting = 0;
        foreach (var u in validUrls)
        {
            var norm = _urlNormalizer.TryNormalize(u, out var n, out _) ? n : u;
            var existing = await _sources.FindExistingInProjectAsync(request.ProjectId, candidateId: null, [norm], ct);
            if (existing is not null)
                skippedExisting++;
            else
                newUrls.Add(u);
        }

        if (newUrls.Count == 0)
        {
            return Ok(new
            {
                ok = true,
                alreadyAdded = true,
                message = "Seçilen veri seti bu projeye zaten eklenmiştir."
            });
        }

        var jobName = string.IsNullOrWhiteSpace(request.JobName)
            ? $"Discovery ({newUrls.Count} sources)"
            : request.JobName.Trim();

        var options = new ResearchOptions
        {
            Urls = newUrls,
            AutoDiscover = false,
            AutoSchema = true,
            TargetDatasetCount = 0,
            CollectionMode = CollectionMode.WebCollection,
            MaxSources = Math.Max(newUrls.Count, 50),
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

        var msg = skippedExisting > 0
            ? $"{newUrls.Count} yeni kaynak projeye eklendi ({skippedExisting} kaynak zaten eklenmişti)."
            : _localizer["discovery.addModal.success"].Value;
        TempData["Success"] = msg;
        var redirectUrl = Url.Action("Details", "ResearchJobs", new { id = result.Value.Id }) ?? $"/ResearchJobs/Details/{result.Value.Id}";
        return Ok(new { ok = true, alreadyAdded = false, jobId = result.Value.Id, message = msg, redirectUrl });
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
            return RedirectToAction(nameof(Index), new { tab = "files" });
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

    private static List<string> ParseColumnsList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        return raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToList();
    }
}
