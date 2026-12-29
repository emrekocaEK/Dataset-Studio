using System.Text.Json;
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
public sealed class ResearchWizardController : Controller
{
    private readonly IProjectService _projectService;
    private readonly IResearchJobService _researchJobService;
    private readonly ISettingsService _settingsService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public ResearchWizardController(
        IProjectService projectService,
        IResearchJobService researchJobService,
        ISettingsService settingsService,
        IStringLocalizer<SharedResource> localizer)
    {
        _projectService = projectService;
        _researchJobService = researchJobService;
        _settingsService = settingsService;
        _localizer = localizer;
    }

    [HttpGet("/ResearchJobs/New")]
    public async Task<IActionResult> New(Guid? projectId = null, string? topic = null, string? urls = null, CancellationToken ct = default)
    {
        var model = new ResearchWizardViewModel
        {
            Topic = topic?.Trim(),
            JobName = string.IsNullOrWhiteSpace(topic)
                ? $"Research {DateTime.Now:yyyy-MM-dd HH:mm}"
                : $"{topic.Trim()[..Math.Min(topic.Trim().Length, 60)]} Research",
            UrlsText = FormatInitialUrls(urls)
        };

        await PopulateReferenceDataAsync(model, projectId, ct);

        var defaultsResult = await _settingsService.GetDefaultsAsync(ct);
        if (defaultsResult.IsSuccess && defaultsResult.Value is not null)
        {
            var d = defaultsResult.Value;
            model.MaxSources = d.DefaultMaxSources;
            model.MaxDepth = d.DefaultMaxDepth;
            model.Parallelism = d.DefaultParallelism;
            model.RequestDelayMs = d.DefaultRequestDelayMs;
            model.RespectRobotsTxt = d.DefaultRespectRobotsTxt;
            model.UseAiExtraction = d.DefaultUseAiExtraction;
        }

        return View("~/Views/ResearchJobs/New.cshtml", model);
    }

    [HttpPost("/ResearchJobs/New")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> New(ResearchWizardViewModel model, CancellationToken ct = default)
    {
        var hasExplicitCustomColumns = !model.QuickAutoLaunch
                                       && !string.Equals(Request.Form["SchemaMode"].FirstOrDefault(), "auto", StringComparison.OrdinalIgnoreCase)
                                       && !string.IsNullOrWhiteSpace(model.ColumnsJson)
                                       && model.ColumnsJson.Trim() != "[]";
        var isAutoSchema = model.QuickAutoLaunch || (!hasExplicitCustomColumns && string.Equals(model.SchemaMode, "auto", StringComparison.OrdinalIgnoreCase));

        List<ColumnDefinition> columns = [];
        if (!isAutoSchema)
        {
            try
            {
                columns = JsonSerializer.Deserialize<List<ColumnDefinition>>(
                    string.IsNullOrWhiteSpace(model.ColumnsJson) ? "[]" : model.ColumnsJson,
                    ResearchOptions.JsonOptions) ?? [];
            }
            catch (JsonException)
            {
                columns = [];
                ModelState.AddModelError(nameof(model.ColumnsJson), _localizer["wizard.schema.importInvalid"].Value);
            }

            var colErrors = DomainValidators.ValidateColumns(columns, allowEmpty: true);
            foreach (var err in colErrors)
            {
                ModelState.AddModelError(nameof(model.ColumnsJson), err);
            }
        }
        else if (!string.IsNullOrWhiteSpace(model.ColumnsJson) && model.ColumnsJson.Trim() != "[]")
        {
            // Keep existing project columns when adding auto-expanding research onto an existing project
            try
            {
                columns = JsonSerializer.Deserialize<List<ColumnDefinition>>(model.ColumnsJson, ResearchOptions.JsonOptions) ?? [];
            }
            catch (JsonException)
            {
                columns = [];
            }
        }

        if (string.IsNullOrWhiteSpace(model.JobName))
        {
            model.JobName = string.IsNullOrWhiteSpace(model.Topic)
                ? $"Araştırma {DateTime.Now:yyyy-MM-dd HH:mm}"
                : $"{model.Topic.Trim()[..Math.Min(model.Topic.Trim().Length, 60)]}";
            ModelState.Remove(nameof(model.JobName));
        }

        var isNewProject = string.Equals(model.ProjectMode, "new", StringComparison.OrdinalIgnoreCase);
        if (isNewProject)
        {
            if (string.IsNullOrWhiteSpace(model.NewProjectName))
            {
                ModelState.AddModelError(nameof(model.NewProjectName), "Project name is required.");
            }
        }
        else if (!model.ProjectId.HasValue || model.ProjectId.Value == Guid.Empty)
        {
            ModelState.AddModelError(nameof(model.ProjectId), "Please select a project.");
        }

        var parsedUrls = ParseLines(model.UrlsText)
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parsedUrls.Count == 0 && (!model.AutoDiscover || string.IsNullOrWhiteSpace(model.Topic)))
        {
            ModelState.AddModelError(nameof(model.UrlsText), _localizer["wizard.sources.errNeedSource"].Value);
        }

        if (!ModelState.IsValid)
        {
            await PopulateReferenceDataAsync(model, model.ProjectId, ct);
            model.ColumnsJson = JsonSerializer.Serialize(columns, ResearchOptions.JsonOptions);
            TempData["Error"] = _localizer["wizard.error.validation"].Value;
            return View("~/Views/ResearchJobs/New.cshtml", model);
        }

        Guid targetProjectId;
        if (isNewProject)
        {
            var projectResult = await _projectService.CreateAsync(new CreateProjectRequest(
                model.NewProjectName!.Trim(),
                model.NewProjectDescription?.Trim(),
                model.Topic?.Trim(),
                columns), ct);

            if (projectResult.IsFailure || projectResult.Value is null)
            {
                ModelState.AddModelError(string.Empty, projectResult.ErrorMessage ?? _localizer["common.unexpectedError"].Value);
                await PopulateReferenceDataAsync(model, model.ProjectId, ct);
                model.ColumnsJson = JsonSerializer.Serialize(columns, ResearchOptions.JsonOptions);
                return View("~/Views/ResearchJobs/New.cshtml", model);
            }

            targetProjectId = projectResult.Value.Id;
        }
        else
        {
            targetProjectId = model.ProjectId!.Value;
        }

        int? durationMinutes = model.DurationPreset?.ToLowerInvariant() switch
        {
            "5" => 5,
            "15" => 15,
            "30" => 30,
            "60" => 60,
            "180" => 180,
            "unlimited" => null,
            "custom" => model.CustomDurationMinutes.HasValue ? Math.Clamp(model.CustomDurationMinutes.Value, 1, 1440) : 15,
            _ => 15
        };

        var allowedFormats = model.AllowedFormats is { Count: > 0 }
            ? model.AllowedFormats.Distinct().ToList()
            : [DocumentKind.Html, DocumentKind.Csv, DocumentKind.Json, DocumentKind.Jsonl, DocumentKind.Xlsx, DocumentKind.Pdf, DocumentKind.Parquet, DocumentKind.Zip];

        if (isAutoSchema && !allowedFormats.Contains(DocumentKind.Zip))
        {
            allowedFormats.Add(DocumentKind.Zip);
        }

        if (isAutoSchema && !allowedFormats.Contains(DocumentKind.Parquet))
        {
            allowedFormats.Add(DocumentKind.Parquet);
        }

        var autoDiscoverEffective = parsedUrls.Count == 0 ? (model.QuickAutoLaunch || model.AutoDiscover) : model.AutoDiscover;
        // When explicit URLs are given with AutoDiscover=false (e.g. direct crawl tests), don't clamp by default TargetDatasetCount=5.
        var targetDatasetCount = autoDiscoverEffective
            ? Math.Clamp(model.TargetDatasetCount, 0, 100)
            : (Request.Form.ContainsKey("TargetDatasetCount") ? Math.Clamp(model.TargetDatasetCount, 0, 100) : 0);
        var maxSourcesEffective = targetDatasetCount > 0
            ? Math.Max(Math.Clamp(model.MaxSources, 1, 5000), targetDatasetCount * 3)
            : Math.Clamp(model.MaxSources, 1, 5000);

        var options = new ResearchOptions
        {
            Urls = parsedUrls,
            AutoDiscover = autoDiscoverEffective,
            AutoSchema = isAutoSchema || columns.Count == 0,
            TargetDatasetCount = targetDatasetCount,
            IncludeDatasetPlatforms = model.IncludeDatasetPlatforms,
            IncludeWebSearch = model.IncludeWebSearch,
            MaxSources = maxSourcesEffective,
            MaxDepth = (model.QuickAutoLaunch && parsedUrls.Count == 0) ? 0 : Math.Clamp(model.MaxDepth, 0, 5),
            SameDomainOnly = model.SameDomainOnly,
            MaxPagesPerDomain = Math.Clamp(model.MaxPagesPerDomain, 1, 1000),
            DurationMinutes = durationMinutes,
            UseAiExtraction = model.UseAiExtraction,
            UseFirecrawl = model.UseFirecrawl,
            AllowedFormats = allowedFormats,
            IncludeKeywords = ParseKeywords(model.IncludeKeywordsText),
            ExcludeKeywords = ParseKeywords(model.ExcludeKeywordsText),
            UrlIncludePatterns = ParseKeywords(model.UrlIncludePatternsText),
            UrlExcludePatterns = ParseKeywords(model.UrlExcludePatternsText),
            MinTextLength = Math.Max(0, model.MinTextLength),
            RespectRobotsTxt = model.RespectRobotsTxt,
            Parallelism = Math.Clamp(model.Parallelism, 1, 16),
            RequestDelayMs = Math.Clamp(model.RequestDelayMs, 0, 60000),
            MaxRetries = Math.Clamp(model.MaxRetries, 0, 10),
            PreferredExportFormat = model.PreferredExportFormat,
            RecordContainerSelector = string.IsNullOrWhiteSpace(model.RecordContainerSelector) ? null : model.RecordContainerSelector.Trim()
        };

        var newColumnsToSave = (!isNewProject && model.SaveSchemaChanges && columns.Count > 0) ? columns : null;
        var jobRequest = new CreateResearchJobRequest(
            targetProjectId,
            model.JobName.Trim(),
            string.IsNullOrWhiteSpace(model.Topic) ? null : model.Topic.Trim(),
            options,
            newColumnsToSave);

        var jobResult = await _researchJobService.CreateAndStartAsync(jobRequest, ct);
        if (jobResult.IsFailure || jobResult.Value is null)
        {
            ModelState.AddModelError(string.Empty, jobResult.ErrorMessage ?? _localizer["common.unexpectedError"].Value);
            await PopulateReferenceDataAsync(model, targetProjectId, ct);
            model.ColumnsJson = JsonSerializer.Serialize(columns, ResearchOptions.JsonOptions);
            return View("~/Views/ResearchJobs/New.cshtml", model);
        }

        TempData["Success"] = _localizer["wizard.launchedToast"].Value;
        return RedirectToAction("Details", "ResearchJobs", new { id = jobResult.Value.Id });
    }

    private async Task PopulateReferenceDataAsync(ResearchWizardViewModel model, Guid? selectedProjectId, CancellationToken ct)
    {
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);
        if (projectsResult.IsFailure || projectsResult.Value is null)
        {
            model.LoadError = projectsResult.ErrorMessage ?? _localizer["wizard.error.load"].Value;
            model.Projects = [];
            return;
        }

        model.Projects = projectsResult.Value;

        var schemas = new Dictionary<Guid, string>();
        foreach (var p in model.Projects)
        {
            var detail = await _projectService.GetDetailAsync(p.Id, ct);
            if (detail.IsSuccess && detail.Value is not null)
            {
                schemas[p.Id] = JsonSerializer.Serialize(detail.Value.Columns, ResearchOptions.JsonOptions);
            }
        }
        model.ProjectSchemasJson = schemas;

        if (model.Projects.Count == 0)
        {
            model.ProjectMode = "new";
        }
        else if (selectedProjectId.HasValue && model.Projects.Any(p => p.Id == selectedProjectId.Value))
        {
            model.ProjectMode = "existing";
            model.ProjectId = selectedProjectId.Value;
        }
        else if (!model.ProjectId.HasValue)
        {
            model.ProjectId = model.Projects[0].Id;
        }

        if (string.IsNullOrWhiteSpace(model.ColumnsJson) || model.ColumnsJson == "[]")
        {
            if (model.ProjectId.HasValue && schemas.TryGetValue(model.ProjectId.Value, out var existingJson) && existingJson != "[]")
            {
                model.ColumnsJson = existingJson;
            }
            else
            {
                model.ColumnsJson = "[]";
                model.SchemaMode = "auto";
            }
        }
    }

    private static string? FormatInitialUrls(string? rawUrls)
    {
        if (string.IsNullOrWhiteSpace(rawUrls))
            return null;

        var parts = rawUrls
            .Split(['\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return string.Join(Environment.NewLine, parts);
    }

    private static List<string> ParseLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        return text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static List<string> ParseKeywords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        return text
            .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
