using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Services;

public sealed class ExportService : IExportService
{
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly IDatasetRecordRepository _records;
    private readonly IDatasetVersionRepository _versions;
    private readonly IExportRepository _exports;
    private readonly IEnumerable<IDatasetExporter> _exporters;
    private readonly IFileStorage _storage;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;

    public ExportService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        IDatasetVersionRepository versions,
        IExportRepository exports,
        IEnumerable<IDatasetExporter> exporters,
        IFileStorage storage,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
        _versions = versions;
        _exports = exports;
        _exporters = exporters;
        _storage = storage;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
    }

    public async Task<Result<ExportDto>> CreateExportAsync(CreateExportRequest request, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, request.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<ExportDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var exporter = _exporters.FirstOrDefault(e => e.Format == request.Format);
        if (exporter is null)
            return Result<ExportDto>.Failure(ErrorCodes.ValidationError, $"Export format '{request.Format}' is not available.");

        var project = projResult.Value!;
        var columns = await GetColumnsAsync(project, request.VersionId, ct);
        if (!request.VersionId.HasValue)
        {
            var liveCount = await _records.CountAsync(projectId: project.Id, ct: ct);
            if (liveCount == 0)
                return Result<ExportDto>.Validation(["Henüz veri kaydı bulunmuyor. Dışa aktarmadan önce veri toplayın veya dosya yükleyin."]);

            if (columns.Count == 0)
            {
                var sample = await _records.QueryGridAsync(new RecordGridQuery { ProjectId = project.Id, Page = 1, PageSize = 50 }, ct);
                var sampleDicts = sample.Items.Select(r => RecordData.Deserialize(r.DataJson)).ToList();
                var keys = sampleDicts.SelectMany(d => d.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
                columns = keys.Select(k => new ColumnDefinition
                {
                    Name = k,
                    DisplayName = Domain.Rules.ColumnNameSanitizer.ToDisplayName(k, k),
                    DataType = Processing.ColumnTypeInferrer.InferType(sampleDicts.Select(d => d.TryGetValue(k, out var v) ? v : null))
                }).ToList();
            }
        }
        if (columns.Count == 0)
            return Result<ExportDto>.Validation(["Henüz veri kaydı veya şema sütunu bulunmuyor. Önce veri toplayın veya dosya yükleyin."]);
        var exportId = Guid.NewGuid();
        var baseName = ServiceHelpers.SanitizeFileName(project.Name);
        var writeOptions = new ExportWriteOptions(request.IncludeMetadataColumns, baseName);

        var totalRows = 0;
        string storedPath;
        long fileSize;

        using var ms = new MemoryStream();
        if (request.SplitMode == SplitMode.SeparateFilesZip)
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var splits = new[] { DataSplit.Train, DataSplit.Validation, DataSplit.Test, DataSplit.None };
                foreach (var split in splits)
                {
                    var rows = await LoadRowsAsync(project.Id, request.VersionId, split, ct);
                    if (rows.Count == 0)
                        continue;

                    totalRows += rows.Count;
                    var entryName = $"{baseName}-{split.ToString().ToLowerInvariant()}.{exporter.Extension.TrimStart('.')}";
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await exporter.WriteAsync(ToAsyncEnumerable(rows), columns, writeOptions, entryStream, ct);
                }
            }
            ms.Position = 0;
            fileSize = ms.Length;
            storedPath = await _storage.SaveAsync(StorageCategories.Exports, $"{project.Id:N}/{exportId:N}.zip", ms, ct);
        }
        else
        {
            DataSplit? filterSplit = request.SplitMode switch
            {
                SplitMode.Train => DataSplit.Train,
                SplitMode.Validation => DataSplit.Validation,
                SplitMode.Test => DataSplit.Test,
                _ => null
            };

            if (request.VersionId.HasValue)
            {
                var rows = await LoadRowsAsync(project.Id, request.VersionId, filterSplit, ct);
                totalRows = rows.Count;
                await exporter.WriteAsync(ToAsyncEnumerable(rows), columns, writeOptions, ms, ct);
            }
            else
            {
                var counter = new RowCounter();
                await exporter.WriteAsync(StreamLiveRowsAsync(project.Id, filterSplit, counter, ct), columns, writeOptions, ms, ct);
                totalRows = counter.Count;
            }

            ms.Position = 0;
            fileSize = ms.Length;
            var ext = exporter.Extension.TrimStart('.');
            storedPath = await _storage.SaveAsync(StorageCategories.Exports, $"{project.Id:N}/{exportId:N}.{ext}", ms, ct);
        }

        var now = _clock.UtcNow;
        var export = new DatasetExport
        {
            Id = exportId,
            ProjectId = project.Id,
            VersionId = request.VersionId,
            Format = request.Format,
            SplitMode = request.SplitMode,
            FilePath = storedPath,
            FileSize = fileSize,
            RecordCount = totalRows,
            OptionsJson = JsonSerializer.Serialize(new { request.IncludeMetadataColumns }, ResearchOptions.JsonOptions),
            CreatedById = _currentUser.UserId!.Value,
            CreatedAt = now
        };

        await _exports.AddAsync(export, ct);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("export.created", "DatasetExport", export.Id.ToString(), project.Id, new
        {
            format = request.Format.ToString(),
            splitMode = request.SplitMode.ToString(),
            recordCount = totalRows,
            fileSize
        }, ct);

        return Result<ExportDto>.Success(ToDto(export));
    }

    public async Task<Result<IReadOnlyList<ExportDto>>> ListExportsAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<IReadOnlyList<ExportDto>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var list = await _exports.ListByProjectAsync(projectId, ct);
        return Result<IReadOnlyList<ExportDto>>.Success(list.Select(ToDto).ToList());
    }

    public async Task<Result<(Stream Stream, string FileName, string ContentType)>> OpenExportAsync(Guid exportId, CancellationToken ct = default)
    {
        var export = await _exports.GetByIdAsync(exportId, ct);
        if (export is null)
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Export not found.");

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, export.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<(Stream, string, string)>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (!_storage.Exists(export.FilePath))
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Export file not found on disk.");

        var baseName = ServiceHelpers.SanitizeFileName(projResult.Value!.Name);
        if (export.SplitMode == SplitMode.SeparateFilesZip)
        {
            return Result<(Stream, string, string)>.Success((
                _storage.OpenRead(export.FilePath),
                $"{baseName}-splits.zip",
                "application/zip"));
        }

        var exporter = _exporters.FirstOrDefault(e => e.Format == export.Format);
        var ext = exporter?.Extension.TrimStart('.') ?? export.Format.ToString().ToLowerInvariant();
        var contentType = exporter?.ContentType ?? "application/octet-stream";
        var suffix = export.SplitMode == SplitMode.All ? "" : $"-{export.SplitMode.ToString().ToLowerInvariant()}";

        return Result<(Stream, string, string)>.Success((
            _storage.OpenRead(export.FilePath),
            $"{baseName}{suffix}.{ext}",
            contentType));
    }

    private async Task<IReadOnlyList<ColumnDefinition>> GetColumnsAsync(Project project, Guid? versionId, CancellationToken ct)
    {
        if (versionId.HasValue)
        {
            var version = await _versions.GetByIdAsync(versionId.Value, ct);
            if (version is not null && version.ProjectId == project.Id && !string.IsNullOrWhiteSpace(version.SchemaSnapshotJson))
            {
                return JsonSerializer.Deserialize<List<ColumnDefinition>>(version.SchemaSnapshotJson, ResearchOptions.JsonOptions) ?? [];
            }
        }

        var schema = project.CurrentSchemaId.HasValue
            ? await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
            : await _schemas.GetLatestAsync(project.Id, ct);
        return schema?.GetColumns() ?? [];
    }

    private async IAsyncEnumerable<ExportRow> StreamLiveRowsAsync(
        Guid projectId,
        DataSplit? split,
        RowCounter counter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        const int BatchSize = 1000;
        DateTimeOffset? afterCreatedAt = null;
        Guid? afterId = null;

        while (true)
        {
            // Each batch materializes and closes its NpgsqlDataReader BEFORE ResolveBatchAsync executes GetSourceUrlsAsync.
            var batch = await _records.ListBatchAfterAsync(projectId, sourceId: null, split, afterCreatedAt, afterId, BatchSize, ct);
            if (batch.Count == 0)
                break;

            var last = batch[^1];
            afterCreatedAt = last.CreatedAt;
            afterId = last.Id;

            foreach (var row in await ResolveBatchAsync(batch.ToList(), ct))
            {
                counter.Count++;
                yield return row;
            }

            if (batch.Count < BatchSize)
                break;
        }
    }

    private async Task<List<ExportRow>> ResolveBatchAsync(List<DatasetRecord> batch, CancellationToken ct)
    {
        var rawIds = batch.Where(r => r.RawRecordId.HasValue).Select(r => r.RawRecordId!.Value).Distinct().ToList();
        var urls = rawIds.Count > 0 ? await _records.GetSourceUrlsAsync(rawIds, ct) : new Dictionary<Guid, string>();
        return batch.Select(r => new ExportRow(
            r.Id,
            r.RawRecordId.HasValue && urls.TryGetValue(r.RawRecordId.Value, out var url) ? url : null,
            r.Split,
            RecordData.Deserialize(r.DataJson))).ToList();
    }

    private async Task<List<ExportRow>> LoadRowsAsync(Guid projectId, Guid? versionId, DataSplit? split, CancellationToken ct)
    {
        if (versionId.HasValue)
        {
            var version = await _versions.GetByIdAsync(versionId.Value, ct);
            if (version is null || version.ProjectId != projectId || !_storage.Exists(version.SnapshotPath))
                return [];

            var snap = await VersionService.ReadSnapshotAsync(_storage.OpenRead(version.SnapshotPath), ct);
            return snap
                .Where(r => !split.HasValue || r.Split == split.Value)
                .Select(r => new ExportRow(r.Id, null, r.Split, RecordData.Deserialize(r.DataJson)))
                .ToList();
        }

        var live = await _records.ListAllByProjectAsync(projectId, split, ct);
        return await ResolveBatchAsync(live.ToList(), ct);
    }

    private static async IAsyncEnumerable<ExportRow> ToAsyncEnumerable(IEnumerable<ExportRow> rows)
    {
        foreach (var row in rows)
        {
            yield return row;
            await Task.CompletedTask;
        }
    }

    private static ExportDto ToDto(DatasetExport e) => new(
        e.Id,
        e.ProjectId,
        e.VersionId,
        e.Format,
        e.SplitMode,
        e.FileSize,
        e.RecordCount,
        e.CreatedAt);

    private sealed class RowCounter
    {
        public int Count { get; set; }
    }
}
