using System.Text.Json;
using System.Text.Json.Serialization;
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
public sealed class DatasetsController : Controller
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<int> AllowedPageSizes = [50, 100, 500];

    private readonly IDatasetService _datasetService;
    private readonly IProjectService _projectService;
    private readonly IExportService _exportService;
    private readonly IVersionService _versionService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public DatasetsController(
        IDatasetService datasetService,
        IProjectService projectService,
        IExportService exportService,
        IVersionService versionService,
        IStringLocalizer<SharedResource> localizer)
    {
        _datasetService = datasetService;
        _projectService = projectService;
        _exportService = exportService;
        _versionService = versionService;
        _localizer = localizer;
    }

    [HttpGet("/Datasets")]
    public async Task<IActionResult> Index(Guid? projectId = null, CancellationToken ct = default)
    {
        var listResult = await _datasetService.ListDatasetsAsync(ct);
        var collectedResult = await _datasetService.ListCollectedDatasetsAsync(projectId, ct);
        var projectsResult = await _projectService.ListAsync(includeArchived: false, ct: ct);

        var model = listResult.IsSuccess
            ? new DatasetsIndexViewModel
            {
                Datasets = listResult.Value ?? [],
                CollectedDatasets = collectedResult.IsSuccess ? (collectedResult.Value ?? []) : [],
                Projects = projectsResult.IsSuccess ? (projectsResult.Value ?? []) : [],
                FilterProjectId = projectId
            }
            : new DatasetsIndexViewModel { ErrorMessage = listResult.ErrorMessage ?? _localizer["datasets.index.loadError"].Value };

        return View(model);
    }

    [HttpGet("/Datasets/Details/{id:guid}")]
    public async Task<IActionResult> Details(Guid id, Guid? sourceId = null, string? tab = null, bool openExport = false, CancellationToken ct = default)
    {
        var projectResult = await _projectService.GetDetailAsync(id, ct);
        if (projectResult.IsFailure || projectResult.Value is null)
        {
            if (projectResult.ErrorCode == ErrorCodes.NotFound)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
            }
            return View(new DatasetDetailsViewModel
            {
                ErrorMessage = projectResult.ErrorMessage ?? _localizer["datasets.details.notFound"].Value
            });
        }

        var collectedResult = await _datasetService.ListCollectedDatasetsAsync(id, ct);
        var collected = collectedResult.IsSuccess ? (collectedResult.Value ?? []) : [];

        CollectedDatasetSummaryDto? selectedDataset = null;
        if (sourceId.HasValue)
            selectedDataset = collected.FirstOrDefault(c => c.SourceId == sourceId.Value);
        else if (collected.Count > 1)
            selectedDataset = collected[0];
        else if (collected.Count == 1)
            selectedDataset = collected[0];

        var exportsResult = await _exportService.ListExportsAsync(id, ct);
        var versionsResult = await _versionService.ListVersionsAsync(id, ct);
        var sourcesResult = await _datasetService.ListSourcesAsync(id, page: 1, pageSize: 100, ct);

        var normalizedTab = (tab ?? "grid").Trim().ToLowerInvariant();
        if (normalizedTab is not ("grid" or "exports" or "versions" or "sources"))
        {
            normalizedTab = "grid";
        }

        var model = new DatasetDetailsViewModel
        {
            Project = projectResult.Value,
            CollectedDatasets = collected,
            SelectedDataset = selectedDataset,
            SelectedSourceId = selectedDataset?.SourceId,
            Exports = exportsResult.IsSuccess ? (exportsResult.Value ?? []) : [],
            Versions = versionsResult.IsSuccess ? (versionsResult.Value ?? []) : [],
            Sources = sourcesResult.IsSuccess ? (sourcesResult.Value ?? []) : [],
            SourcesCount = projectResult.Value.SourceCount,
            ActiveTab = normalizedTab,
            OpenExportModal = openExport
        };

        return View(model);
    }

    [HttpGet("/Datasets/Records/{id:guid}")]
    public async Task<IActionResult> Records(
        Guid id,
        Guid? sourceId = null,
        int page = 1,
        int pageSize = 50,
        string? sortColumn = null,
        bool sortDesc = false,
        string? search = null,
        string? split = null,
        bool onlyDuplicates = false,
        CancellationToken ct = default)
    {
        var query = BuildGridQuery(id, sourceId, page, pageSize, sortColumn, sortDesc, search, split, onlyDuplicates);
        var result = await _datasetService.QueryGridAsync(query, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value!);
    }

    [HttpPost("/Datasets/DeleteSource/{sourceId:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteSource(Guid sourceId, string? returnUrl = null, CancellationToken ct = default)
    {
        var isAjax = string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
        var result = await _datasetService.DeleteCollectedDatasetAsync(sourceId, ct);
        if (result.IsFailure)
        {
            if (isAjax) return ApiError(result);
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
            return Redirect(!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/Datasets");
        }

        var msg = "Toplanan veri seti silindi.";
        TempData["Success"] = msg;
        var targetUrl = !string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl) ? returnUrl : "/Datasets";
        if (isAjax) return JsonOk(new { ok = true, message = msg, redirectUrl = targetUrl });
        return Redirect(targetUrl);
    }

    [HttpPatch("/Datasets/UpdateCell/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateCell(Guid id, [FromBody] UpdateCellRequest? request, CancellationToken ct)
    {
        if (request is null || request.RecordId == Guid.Empty || string.IsNullOrWhiteSpace(request.Column))
        {
            return BadRequestJson(_localizer["datasets.grid.cellSaveError"].Value);
        }

        var result = await _datasetService.UpdateCellAsync(id, request.RecordId, request.Column.Trim(), request.Value, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value!);
    }

    [HttpPost("/Datasets/AddRow/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddRow(Guid id, [FromBody] AddRowRequest? request, CancellationToken ct)
    {
        if (request is null)
        {
            return BadRequestJson(_localizer["datasets.grid.rowAddError"].Value);
        }

        var values = request.Values ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var result = await _datasetService.AddRowAsync(id, values, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value!);
    }

    [HttpPost("/Datasets/BulkDelete/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BulkDelete(Guid id, [FromBody] BulkDeleteRequest? request, CancellationToken ct)
    {
        if (request?.RecordIds is null || request.RecordIds.Count == 0)
        {
            return JsonOk(new { deletedCount = 0 });
        }

        var result = await _datasetService.BulkDeleteAsync(id, request.RecordIds, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(new { deletedCount = result.Value });
    }

    [HttpPost("/Datasets/Clear/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Clear(Guid id, [FromForm] bool resetSchema = true, CancellationToken ct = default)
    {
        var isAjax = string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
        var result = await _datasetService.ClearTableAsync(id, resetSchema, ct);
        if (result.IsFailure)
        {
            if (isAjax) return ApiError(result);
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        var msg = _localizer["datasets.clear.success", result.Value].Value;
        if (isAjax) return JsonOk(new { ok = true, deletedCount = result.Value, message = msg });
        TempData["Success"] = msg;
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("/Datasets/Delete/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        var isAjax = string.Equals(Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
        var result = await _projectService.DeleteAsync(id, ct);
        if (result.IsFailure)
        {
            if (isAjax) return ApiError(result);
            TempData["Error"] = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value;
            return RedirectToAction(nameof(Index));
        }

        TempData["Success"] = _localizer["datasets.delete.success"].Value;
        if (isAjax) return JsonOk(new { ok = true, redirectUrl = "/Datasets" });
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("/Datasets/DeleteColumn/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteColumn(Guid id, [FromBody] DeleteColumnRequest? request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Column))
            return BadRequestJson(_localizer["datasets.column.deleteError"].Value);

        var result = await _datasetService.DeleteColumnAsync(id, request.Column.Trim(), ct);
        if (result.IsFailure)
            return ApiError(result);

        return JsonOk(new { ok = true, column = request.Column.Trim(), message = _localizer["datasets.column.deleteSuccess"].Value });
    }

    [HttpGet("/Datasets/Compare/{id:guid}")]
    public async Task<IActionResult> Compare(Guid id, [FromQuery] Guid recordId, CancellationToken ct)
    {
        if (recordId == Guid.Empty)
        {
            return BadRequestJson(_localizer["datasets.compare.loadError"].Value);
        }

        var result = await _datasetService.CompareWithRawAsync(id, recordId, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value!);
    }

    [HttpGet("/Datasets/DownloadCsv/{id:guid}")]
    public async Task<IActionResult> DownloadCsv(
        Guid id,
        Guid? sourceId = null,
        string? sortColumn = null,
        bool sortDesc = false,
        string? search = null,
        string? split = null,
        bool onlyDuplicates = false,
        CancellationToken ct = default)
    {
        var query = BuildGridQuery(id, sourceId, page: 1, pageSize: 500, sortColumn, sortDesc, search, split, onlyDuplicates);
        var result = await _datasetService.DownloadFilteredCsvAsync(query, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        var (stream, fileName, contentType) = result.Value;
        return File(stream, contentType, fileName);
    }

    [HttpPost("/Datasets/Export/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Export(Guid id, CancellationToken ct)
    {
        ExportFormRequest? payload = null;
        if (Request.HasJsonContentType())
        {
            try
            {
                payload = await JsonSerializer.DeserializeAsync<ExportFormRequest>(Request.Body, JsonOptions, ct);
            }
            catch (JsonException)
            {
                return BadRequestJson(_localizer["datasets.export.error"].Value);
            }
        }
        else if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            Guid? versionId = Guid.TryParse(form["versionId"].FirstOrDefault(), out var vid) ? vid : null;
            bool includeMeta = bool.TryParse(form["includeMetadataColumns"].FirstOrDefault(), out var im) && im
                || string.Equals(form["includeMetadataColumns"].FirstOrDefault(), "on", StringComparison.OrdinalIgnoreCase);

            payload = new ExportFormRequest
            {
                Format = form["format"].FirstOrDefault(),
                SplitMode = form["splitMode"].FirstOrDefault(),
                VersionId = versionId,
                IncludeMetadataColumns = includeMeta
            };
        }

        if (payload is null || !TryParseEnum(payload.Format, out ExportFormat format))
        {
            return BadRequestJson(_localizer["datasets.export.error"].Value);
        }

        var splitMode = TryParseEnum(payload.SplitMode, out SplitMode parsedSplit) ? parsedSplit : SplitMode.All;
        var req = new CreateExportRequest(id, format, splitMode, payload.VersionId, payload.IncludeMetadataColumns);
        var result = await _exportService.CreateExportAsync(req, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value!);
    }

    [HttpGet("/Datasets/Exports/{id:guid}")]
    public async Task<IActionResult> Exports(Guid id, CancellationToken ct)
    {
        var result = await _exportService.ListExportsAsync(id, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value ?? []);
    }

    [HttpGet("/Datasets/DownloadExport/{exportId:guid}")]
    public async Task<IActionResult> DownloadExport(Guid exportId, CancellationToken ct)
    {
        var result = await _exportService.OpenExportAsync(exportId, ct);
        if (result.IsFailure)
        {
            return result.ErrorCode == ErrorCodes.NotFound
                ? NotFound(result.ErrorMessage)
                : StatusCode(MapStatusCode(result.ErrorCode), result.ErrorMessage);
        }

        var (stream, fileName, contentType) = result.Value;
        return File(stream, contentType, fileName);
    }

    [HttpPost("/Datasets/CreateVersion/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateVersion(Guid id, CancellationToken ct)
    {
        string? note = null;
        if (Request.HasJsonContentType())
        {
            try
            {
                var body = await JsonSerializer.DeserializeAsync<CreateVersionRequest>(Request.Body, JsonOptions, ct);
                note = body?.Note;
            }
            catch (JsonException)
            {
                return BadRequestJson(_localizer["datasets.versions.createError"].Value);
            }
        }
        else if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            note = form["note"].FirstOrDefault();
        }

        var result = await _versionService.CreateVersionAsync(id, note, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value!);
    }

    [HttpGet("/Datasets/Versions/{id:guid}")]
    public async Task<IActionResult> Versions(Guid id, CancellationToken ct)
    {
        var result = await _versionService.ListVersionsAsync(id, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value ?? []);
    }

    [HttpPost("/Datasets/RestoreVersion/{versionId:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RestoreVersion(Guid versionId, CancellationToken ct)
    {
        var result = await _versionService.RestoreVersionAsync(versionId, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(new { restored = true });
    }

    [HttpGet("/Datasets/DownloadVersion/{versionId:guid}")]
    public async Task<IActionResult> DownloadVersion(Guid versionId, CancellationToken ct)
    {
        var result = await _versionService.OpenVersionAsync(versionId, ct);
        if (result.IsFailure)
        {
            return result.ErrorCode == ErrorCodes.NotFound
                ? NotFound(result.ErrorMessage)
                : StatusCode(MapStatusCode(result.ErrorCode), result.ErrorMessage);
        }

        var (stream, fileName, contentType) = result.Value;
        return File(stream, contentType, fileName);
    }

    [HttpGet("/Datasets/Sources/{id:guid}")]
    public async Task<IActionResult> Sources(Guid id, int page = 1, int pageSize = 100, CancellationToken ct = default)
    {
        var safePage = page < 1 ? 1 : page;
        var safeSize = Math.Clamp(pageSize, 1, 200);
        var result = await _datasetService.ListSourcesAsync(id, safePage, safeSize, ct);
        if (result.IsFailure)
        {
            return ApiError(result);
        }

        return JsonOk(result.Value ?? []);
    }

    [HttpGet("/Datasets/DownloadRawFetch/{fetchId:guid}")]
    public async Task<IActionResult> DownloadRawFetch(Guid fetchId, CancellationToken ct)
    {
        var result = await _datasetService.DownloadRawFetchAsync(fetchId, ct);
        if (result.IsFailure)
        {
            return result.ErrorCode == ErrorCodes.NotFound
                ? NotFound(result.ErrorMessage)
                : StatusCode(MapStatusCode(result.ErrorCode), result.ErrorMessage);
        }

        var (stream, fileName, contentType) = result.Value;
        return File(stream, contentType, fileName);
    }

    private RecordGridQuery BuildGridQuery(
        Guid projectId,
        Guid? sourceId,
        int page,
        int pageSize,
        string? sortColumn,
        bool sortDesc,
        string? search,
        string? split,
        bool onlyDuplicates)
    {
        var normalizedPage = page < 1 ? 1 : page;
        var normalizedPageSize = AllowedPageSizes.Contains(pageSize) ? pageSize : 50;

        DataSplit? parsedSplit = null;
        if (!string.IsNullOrWhiteSpace(split) &&
            !string.Equals(split, "all", StringComparison.OrdinalIgnoreCase) &&
            TryParseEnum(split, out DataSplit s))
        {
            parsedSplit = s;
        }

        var columnFilters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in Request.Query)
        {
            var key = kv.Key;
            if (key.Length > 8 && key.StartsWith("filter[", StringComparison.OrdinalIgnoreCase) && key.EndsWith(']'))
            {
                var colName = key[7..^1].Trim();
                var value = kv.Value.FirstOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(colName) && !string.IsNullOrEmpty(value))
                {
                    columnFilters[colName] = value;
                }
            }
        }

        return new RecordGridQuery
        {
            ProjectId = projectId,
            SourceId = sourceId,
            Page = normalizedPage,
            PageSize = normalizedPageSize,
            SortColumn = string.IsNullOrWhiteSpace(sortColumn) ? null : sortColumn.Trim(),
            SortDesc = sortDesc,
            Search = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            ColumnFilters = columnFilters,
            Split = parsedSplit,
            OnlyDuplicates = onlyDuplicates ? true : null
        };
    }

    private static bool TryParseEnum<TEnum>(string? raw, out TEnum value) where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        if (Enum.TryParse(raw.Trim(), ignoreCase: true, out TEnum parsed) && Enum.IsDefined(parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private JsonResult JsonOk(object data) => new(data, JsonOptions)
    {
        StatusCode = StatusCodes.Status200OK
    };

    private JsonResult BadRequestJson(string message) => new(new { error = message, message }, JsonOptions)
    {
        StatusCode = StatusCodes.Status400BadRequest
    };

    private JsonResult ApiError(Result result) => new(
        new
        {
            error = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value,
            message = result.ErrorMessage ?? _localizer["common.unexpectedError"].Value,
            errorCode = result.ErrorCode,
            validationErrors = result.ValidationErrors
        },
        JsonOptions)
    {
        StatusCode = MapStatusCode(result.ErrorCode)
    };

    private static int MapStatusCode(string? errorCode) => errorCode switch
    {
        ErrorCodes.NotFound => StatusCodes.Status404NotFound,
        ErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
        ErrorCodes.Conflict or ErrorCodes.InvalidState => StatusCodes.Status409Conflict,
        ErrorCodes.ValidationError => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status400BadRequest
    };
}
