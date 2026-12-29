using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Services;

public sealed class DatasetService : IDatasetService
{
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly SchemaService _schemaService;
    private readonly IDatasetRecordRepository _records;
    private readonly IRawRecordRepository _rawRecords;
    private readonly IDatasetVersionRepository _versions;
    private readonly ISourceRepository _sources;
    private readonly IFileStorage _storage;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;

    public DatasetService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        SchemaService schemaService,
        IDatasetRecordRepository records,
        IRawRecordRepository rawRecords,
        IDatasetVersionRepository versions,
        ISourceRepository sources,
        IFileStorage storage,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit)
    {
        _projects = projects;
        _schemas = schemas;
        _schemaService = schemaService;
        _records = records;
        _rawRecords = rawRecords;
        _versions = versions;
        _sources = sources;
        _storage = storage;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
    }

    public async Task<Result<IReadOnlyList<DatasetListItemDto>>> ListDatasetsAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<DatasetListItemDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        Guid? ownerFilter = _currentUser.IsAdmin ? null : userResult.Value;
        var projects = await _projects.ListAsync(ownerFilter, includeArchived: false, ct: ct);

        var items = new List<DatasetListItemDto>(projects.Count);
        foreach (var p in projects)
        {
            var recordCount = await _records.CountAsync(projectId: p.Id, ct: ct);
            var rawCount = await _rawRecords.CountByProjectAsync(p.Id, ct);
            var versionCount = (await _versions.ListByProjectAsync(p.Id, ct)).Count;
            var dupPage = await _records.QueryGridAsync(new RecordGridQuery
            {
                ProjectId = p.Id,
                Page = 1,
                PageSize = 1,
                OnlyDuplicates = true
            }, ct);

            items.Add(new DatasetListItemDto(
                p.Id,
                p.Name,
                p.Topic,
                recordCount,
                rawCount,
                versionCount,
                dupPage.TotalCount,
                p.UpdatedAt));
        }

        return Result<IReadOnlyList<DatasetListItemDto>>.Success(items);
    }

    public async Task<Result<IReadOnlyList<CollectedDatasetSummaryDto>>> ListCollectedDatasetsAsync(
        Guid? projectId = null,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<CollectedDatasetSummaryDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        Guid? ownerFilter = _currentUser.IsAdmin ? null : userResult.Value;
        if (projectId.HasValue)
        {
            var projCheck = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId.Value, ct);
            if (projCheck.IsFailure)
                return Result<IReadOnlyList<CollectedDatasetSummaryDto>>.Failure(projCheck.ErrorCode!, projCheck.ErrorMessage!);
        }

        var completedSources = await _sources.ListCompletedDatasetsAsync(ownerFilter, projectId, ct);
        var results = new List<CollectedDatasetSummaryDto>(completedSources.Count);
        var dirty = false;

        foreach (var s in completedSources)
        {
            var projectName = s.Project?.Name ?? "Project";
            var projectTopic = s.Project?.Topic;
            var cols = s.GetColumns();
            var suitability = DatasetSuitabilityAnalyzer.Deserialize(s.SuitabilityJson);

            if (cols.Count == 0 || suitability is null)
            {
                var sampleEntities = await _records.ListBySourceAsync(s.ProjectId, s.Id, maxRows: 2000, ct);
                if (sampleEntities.Count == 0 && s.RecordCount > 0)
                {
                    // Legacy fallback if SourceId wasn't backfilled for a synthetic test row
                    var fallbackProj = await _records.ListBatchAfterAsync(s.ProjectId, sourceId: null, split: null, null, null, 200, ct);
                    sampleEntities = fallbackProj;
                }

                var sampleDicts = sampleEntities.Select(r => RecordData.Deserialize(r.DataJson)).ToList();
                if (cols.Count == 0 && sampleDicts.Count > 0)
                {
                    var keys = sampleDicts.SelectMany(d => d.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
                    cols = keys.Select(k => new ColumnDefinition
                    {
                        Name = k,
                        DisplayName = ColumnNameSanitizer.ToDisplayName(k, k),
                        DataType = ColumnTypeInferrer.InferType(sampleDicts.Take(100).Select(d => d.TryGetValue(k, out var v) ? v : null))
                    }).ToList();
                }

                suitability = DatasetSuitabilityAnalyzer.Analyze(s, projectTopic, cols, sampleDicts, s.RecordCount);

                // Persist lazily computed columns & suitability so future reads are instant
                var tracked = await _sources.GetByIdAsync(s.Id, ct);
                if (tracked is not null)
                {
                    if (tracked.GetColumns().Count == 0 && cols.Count > 0)
                        tracked.SetColumns(cols);
                    tracked.SuitabilityJson = DatasetSuitabilityAnalyzer.Serialize(suitability);
                    _sources.Update(tracked);
                    dirty = true;
                }
            }

            var latestFetch = await _sources.GetLatestFetchAsync(s.Id, ct);
            var sourceDto = new SourceItemDto(
                s.Id,
                s.JobId,
                s.Url,
                s.Domain,
                s.DiscoveryMethod,
                s.Depth,
                s.Status,
                s.Attempts,
                s.DocumentKind,
                s.Title,
                s.LastError,
                s.RecordCount,
                latestFetch?.Id,
                latestFetch?.HttpStatus,
                latestFetch?.ByteSize,
                s.ProcessingStage,
                s.CollectionMode,
                s.DownloadMode,
                s.SplitHint,
                s.ExpectedRowCount,
                s.VerifiedRowCount,
                s.MalformedRowCount,
                s.License,
                s.OriginalFileName,
                latestFetch?.ReusedCachedFile ?? false,
                latestFetch?.Sha256);

            results.Add(new CollectedDatasetSummaryDto(
                s.Id,
                s.ProjectId,
                projectName,
                projectTopic,
                sourceDto,
                cols,
                suitability,
                s.CreatedAt));
        }

        if (dirty)
            await _uow.SaveChangesAsync(ct);

        return Result<IReadOnlyList<CollectedDatasetSummaryDto>>.Success(results);
    }

    public async Task<Result> DeleteCollectedDatasetAsync(Guid sourceId, CancellationToken ct = default)
    {
        var source = await _sources.GetByIdAsync(sourceId, ct);
        if (source is null)
            return Result.Failure(ErrorCodes.NotFound, "Toplanan veri seti bulunamadı.");

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, source.ProjectId, ct);
        if (projResult.IsFailure)
            return Result.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var deletedProcessed = await _records.DeleteBySourceAsync(source.ProjectId, sourceId, ct);
        var deletedRaw = await _rawRecords.DeleteBySourceAsync(source.ProjectId, sourceId, ct);
        await _sources.DeleteByIdAsync(sourceId, ct);

        var project = projResult.Value!;
        project.UpdatedAt = _clock.UtcNow;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("dataset.source_deleted", "Source", sourceId.ToString(), source.ProjectId, new
        {
            title = source.Title ?? source.OriginalFileName ?? source.Url,
            url = source.Url,
            deletedProcessed,
            deletedRaw
        }, ct);

        return Result.Success();
    }

    public async Task<Result<DatasetGridResponseDto>> QueryGridAsync(RecordGridQuery query, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, query.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<DatasetGridResponseDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var columns = await GetColumnsForQueryAsync(project, query.SourceId, ct);

        var paged = await _records.QueryGridAsync(query, ct);
        if (columns.Count == 0 && paged.Items.Count > 0)
        {
            var sampleDicts = paged.Items.Take(50).Select(r => RecordData.Deserialize(r.DataJson)).ToList();
            var keys = sampleDicts.SelectMany(d => d.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
            columns = keys.Select(k => new ColumnDefinition
            {
                Name = k,
                DisplayName = ColumnNameSanitizer.ToDisplayName(k, k),
                DataType = ColumnTypeInferrer.InferType(sampleDicts.Select(d => d.TryGetValue(k, out var v) ? v : null))
            }).ToList();
        }
        var rawIds = paged.Items.Where(r => r.RawRecordId.HasValue).Select(r => r.RawRecordId!.Value).Distinct().ToList();
        var sourceUrls = rawIds.Count > 0
            ? await _records.GetSourceUrlsAsync(rawIds, ct)
            : new Dictionary<Guid, string>();

        var rows = paged.Items.Select(r => new DatasetRecordRowDto(
            r.Id,
            r.RawRecordId,
            RecordData.Deserialize(r.DataJson),
            r.IsDuplicate,
            r.DuplicateOfId,
            r.Split,
            r.RawRecordId.HasValue && sourceUrls.TryGetValue(r.RawRecordId.Value, out var url) ? url : null,
            r.UpdatedAt)).ToList();

        return Result<DatasetGridResponseDto>.Success(new DatasetGridResponseDto(
            columns,
            rows,
            paged.TotalCount,
            paged.Page,
            paged.PageSize,
            paged.TotalPages));
    }

    public async Task<Result<DatasetRecordRowDto>> UpdateCellAsync(
        Guid projectId,
        Guid recordId,
        string column,
        string? value,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<DatasetRecordRowDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (!DomainValidators.IsValidColumnName(column))
            return Result<DatasetRecordRowDto>.Validation([$"Invalid column name '{column}'."]);

        var record = await _records.GetByIdAsync(recordId, ct);
        if (record is null || record.ProjectId != projectId)
            return Result<DatasetRecordRowDto>.Failure(ErrorCodes.NotFound, "Record not found.");

        var columns = await GetColumnsAsync(projResult.Value!, ct);
        var values = RecordData.Deserialize(record.DataJson);
        var colDef = columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase));
        var targetKey = colDef?.Name ?? column;

        string? finalValue = value;
        if (colDef is not null)
        {
            var (ok, coerced) = ValueCoercer.Coerce(value, colDef.DataType);
            finalValue = ok ? coerced : value;
        }

        values[targetKey] = finalValue;
        record.DataJson = RecordData.Serialize(values);
        record.ContentHash = RecordData.ComputeContentHash(values);
        record.UpdatedAt = _clock.UtcNow;
        record.UpdatedById = _currentUser.UserId;
        _records.Update(record);

        projResult.Value!.UpdatedAt = _clock.UtcNow;
        _projects.Update(projResult.Value!);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("record.cell_updated", "DatasetRecord", record.Id.ToString(), projectId, new
        {
            column = targetKey
        }, ct);

        string? sourceUrl = null;
        if (record.RawRecordId.HasValue)
        {
            var urls = await _records.GetSourceUrlsAsync([record.RawRecordId.Value], ct);
            urls.TryGetValue(record.RawRecordId.Value, out sourceUrl);
        }

        return Result<DatasetRecordRowDto>.Success(new DatasetRecordRowDto(
            record.Id,
            record.RawRecordId,
            values,
            record.IsDuplicate,
            record.DuplicateOfId,
            record.Split,
            sourceUrl,
            record.UpdatedAt));
    }

    public async Task<Result<DatasetRecordRowDto>> AddRowAsync(
        Guid projectId,
        Dictionary<string, string?> values,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<DatasetRecordRowDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var columns = await GetColumnsAsync(project, ct);
        var coerced = columns.Count > 0 ? ValueCoercer.CoerceRecord(values, columns) : new Dictionary<string, string?>(values);
        var now = _clock.UtcNow;

        var record = new DatasetRecord
        {
            ProjectId = projectId,
            RawRecordId = null,
            DataJson = RecordData.Serialize(coerced),
            ContentHash = RecordData.ComputeContentHash(coerced),
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedById = _currentUser.UserId
        };

        await _records.AddRangeAsync([record], ct);
        project.UpdatedAt = now;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("record.added", "DatasetRecord", record.Id.ToString(), projectId, ct: ct);

        return Result<DatasetRecordRowDto>.Success(new DatasetRecordRowDto(
            record.Id,
            null,
            coerced,
            record.IsDuplicate,
            record.DuplicateOfId,
            record.Split,
            null,
            record.UpdatedAt));
    }

    public async Task<Result<int>> BulkDeleteAsync(
        Guid projectId,
        IReadOnlyCollection<Guid> recordIds,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<int>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (recordIds is null || recordIds.Count == 0)
            return Result<int>.Success(0);

        var deleted = await _records.DeleteByIdsAsync(projectId, recordIds, ct);
        if (deleted > 0)
        {
            projResult.Value!.UpdatedAt = _clock.UtcNow;
            _projects.Update(projResult.Value!);
            await _uow.SaveChangesAsync(ct);
            await _audit.LogAsync("record.bulk_deleted", "DatasetRecord", projectId.ToString(), projectId, new { count = deleted }, ct);
        }

        return Result<int>.Success(deleted);
    }

    public async Task<Result<RecordCompareDto>> CompareWithRawAsync(Guid projectId, Guid recordId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<RecordCompareDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var record = await _records.GetByIdAsync(recordId, ct);
        if (record is null || record.ProjectId != projectId)
            return Result<RecordCompareDto>.Failure(ErrorCodes.NotFound, "Record not found.");

        var procValues = RecordData.Deserialize(record.DataJson);
        Dictionary<string, string?> rawValues = [];
        string? sourceUrl = null;
        string? extractorKind = null;

        if (record.RawRecordId.HasValue)
        {
            var raw = await _rawRecords.GetByIdAsync(record.RawRecordId.Value, ct);
            if (raw is not null)
            {
                rawValues = RecordData.Deserialize(raw.DataJson);
                extractorKind = raw.ExtractorKind.ToString();
                var urls = await _records.GetSourceUrlsAsync([raw.Id], ct);
                urls.TryGetValue(raw.Id, out sourceUrl);
            }
        }

        var columns = await GetColumnsAsync(projResult.Value!, ct);
        var allKeys = columns.Select(c => c.Name)
            .Concat(rawValues.Keys)
            .Concat(procValues.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var diffs = allKeys.Select(col =>
        {
            rawValues.TryGetValue(col, out var rv);
            procValues.TryGetValue(col, out var pv);
            return new ColumnDiffDto(col, rv, pv, !string.Equals(rv, pv, StringComparison.Ordinal));
        }).ToList();

        return Result<RecordCompareDto>.Success(new RecordCompareDto(
            record.Id,
            record.RawRecordId,
            sourceUrl,
            extractorKind,
            diffs));
    }

    public async Task<Result<(Stream Stream, string FileName, string ContentType)>> DownloadFilteredCsvAsync(
        RecordGridQuery query,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, query.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<(Stream, string, string)>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        string baseFileName = ServiceHelpers.SanitizeFileName(project.Name);
        if (query.SourceId.HasValue)
        {
            var source = await _sources.GetByIdAsync(query.SourceId.Value, ct);
            if (source is not null && source.ProjectId == project.Id)
            {
                var rawLabel = source.Title ?? source.OriginalFileName ?? project.Name;
                baseFileName = ServiceHelpers.SanitizeFileName(Path.GetFileNameWithoutExtension(rawLabel));
                if (string.IsNullOrWhiteSpace(baseFileName))
                    baseFileName = ServiceHelpers.SanitizeFileName(project.Name);
            }
        }

        var columns = await GetColumnsForQueryAsync(project, query.SourceId, ct);
        var hasFilters = !string.IsNullOrWhiteSpace(query.Search)
                         || query.ColumnFilters is { Count: > 0 }
                         || query.Split.HasValue
                         || query.OnlyDuplicates.HasValue
                         || !string.IsNullOrWhiteSpace(query.SortColumn);

        var ms = new MemoryStream();
        await using (var writer = new StreamWriter(ms, new UTF8Encoding(true), leaveOpen: true))
        {
            var colNames = columns.Select(c => c.Name).ToList();
            var headerWritten = colNames.Count > 0;
            if (headerWritten)
                await writer.WriteLineAsync(string.Join(",", colNames.Select(ServiceHelpers.CsvEscape)));

            if (!hasFilters)
            {
                // Unlimited keyset streaming in safe sequential batches (never opens nested readers!)
                const int BatchSize = 2000;
                DateTimeOffset? afterCreatedAt = null;
                Guid? afterId = null;

                while (true)
                {
                    var batch = await _records.ListBatchAfterAsync(query.ProjectId, query.SourceId, split: null, afterCreatedAt, afterId, BatchSize, ct);
                    if (batch.Count == 0)
                        break;

                    var last = batch[^1];
                    afterCreatedAt = last.CreatedAt;
                    afterId = last.Id;

                    foreach (var r in batch)
                    {
                        var values = RecordData.Deserialize(r.DataJson);
                        if (!headerWritten)
                        {
                            colNames = values.Keys.ToList();
                            await writer.WriteLineAsync(string.Join(",", colNames.Select(ServiceHelpers.CsvEscape)));
                            headerWritten = true;
                        }
                        var cells = colNames.Select(c => values.TryGetValue(c, out var v) ? ServiceHelpers.CsvEscape(v) : string.Empty);
                        await writer.WriteLineAsync(string.Join(",", cells));
                    }

                    if (batch.Count < BatchSize)
                        break;
                }
            }
            else
            {
                const int PageSize = 5000;
                var page = 1;
                while (true)
                {
                    var exportQuery = new RecordGridQuery
                    {
                        ProjectId = query.ProjectId,
                        SourceId = query.SourceId,
                        Page = page,
                        PageSize = PageSize,
                        SortColumn = query.SortColumn,
                        SortDesc = query.SortDesc,
                        Search = query.Search,
                        ColumnFilters = query.ColumnFilters,
                        Split = query.Split,
                        OnlyDuplicates = query.OnlyDuplicates
                    };
                    var paged = await _records.QueryGridAsync(exportQuery, ct);
                    if (paged.Items.Count == 0)
                        break;

                    foreach (var r in paged.Items)
                    {
                        var values = RecordData.Deserialize(r.DataJson);
                        if (!headerWritten)
                        {
                            colNames = values.Keys.ToList();
                            await writer.WriteLineAsync(string.Join(",", colNames.Select(ServiceHelpers.CsvEscape)));
                            headerWritten = true;
                        }
                        var cells = colNames.Select(c => values.TryGetValue(c, out var v) ? ServiceHelpers.CsvEscape(v) : string.Empty);
                        await writer.WriteLineAsync(string.Join(",", cells));
                    }

                    if (page >= paged.TotalPages)
                        break;
                    page++;
                }
            }

            await writer.FlushAsync(ct);
        }
        ms.Position = 0;

        var fileName = $"{baseFileName}.csv";
        return Result<(Stream, string, string)>.Success((ms, fileName, "text/csv; charset=utf-8"));
    }

    public async Task<Result<IReadOnlyList<SourceItemDto>>> ListSourcesAsync(
        Guid projectId,
        int page = 1,
        int pageSize = 100,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<IReadOnlyList<SourceItemDto>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var sources = await _sources.ListByProjectAsync(projectId, page, pageSize, ct);
        var dtos = new List<SourceItemDto>(sources.Count);
        foreach (var s in sources)
        {
            var latestFetch = await _sources.GetLatestFetchAsync(s.Id, ct);
            dtos.Add(new SourceItemDto(
                s.Id,
                s.JobId,
                s.Url,
                s.Domain,
                s.DiscoveryMethod,
                s.Depth,
                s.Status,
                s.Attempts,
                s.DocumentKind,
                s.Title,
                s.LastError,
                s.RecordCount,
                latestFetch?.Id,
                latestFetch?.HttpStatus,
                latestFetch?.ByteSize,
                s.ProcessingStage,
                s.CollectionMode,
                s.DownloadMode,
                s.SplitHint,
                s.ExpectedRowCount,
                s.VerifiedRowCount,
                s.MalformedRowCount,
                s.License,
                s.OriginalFileName,
                latestFetch?.ReusedCachedFile ?? false,
                latestFetch?.Sha256));
        }

        return Result<IReadOnlyList<SourceItemDto>>.Success(dtos);
    }

    public async Task<Result<(Stream Stream, string FileName, string ContentType)>> DownloadRawFetchAsync(
        Guid fetchId,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<(Stream, string, string)>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var fetch = await _sources.GetFetchByIdAsync(fetchId, ct);
        if (fetch is null || string.IsNullOrWhiteSpace(fetch.StoragePath))
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Raw fetch file not found.");

        var source = await _sources.GetByIdAsync(fetch.SourceId, ct);
        if (source is null)
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Source not found.");

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, source.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<(Stream, string, string)>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (!_storage.Exists(fetch.StoragePath))
            return Result<(Stream, string, string)>.Failure(ErrorCodes.NotFound, "Stored raw file is missing on disk.");

        var stream = _storage.OpenRead(fetch.StoragePath);
        var fileName = Path.GetFileName(fetch.StoragePath);
        var contentType = string.IsNullOrWhiteSpace(fetch.ContentType) ? "application/octet-stream" : fetch.ContentType;
        return Result<(Stream, string, string)>.Success((stream, fileName, contentType));
    }

    public async Task<Result<int>> ClearTableAsync(Guid projectId, bool resetSchema = true, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<int>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var deletedProcessed = await _records.DeleteByProjectAsync(projectId, ct);
        var deletedRaw = await _rawRecords.DeleteByProjectAsync(projectId, ct);

        if (resetSchema)
        {
            await _schemaService.CreateNextVersionAsync(project, [], ct);
        }
        else
        {
            project.UpdatedAt = _clock.UtcNow;
            _projects.Update(project);
            await _uow.SaveChangesAsync(ct);
        }

        await _audit.LogAsync("dataset.cleared", "Project", projectId.ToString(), projectId, new
        {
            deletedProcessed,
            deletedRaw,
            resetSchema
        }, ct);

        return Result<int>.Success(deletedProcessed);
    }

    public async Task<Result> DeleteColumnAsync(Guid projectId, string column, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        if (!DomainValidators.IsValidColumnName(column))
            return Result.Validation([$"Geçersiz sütun adı: '{column}'."]);

        var project = projResult.Value!;
        var columns = await GetColumnsAsync(project, ct);
        var remaining = columns.Where(c => !string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase)).ToList();
        if (remaining.Count == columns.Count)
            return Result.Failure(ErrorCodes.NotFound, $"Sütun bulunamadı: '{column}'.");

        var schemaRes = await _schemaService.CreateNextVersionAsync(project, remaining, ct);
        if (schemaRes.IsFailure)
            return Result.Failure(schemaRes.ErrorCode!, schemaRes.ErrorMessage!);

        var affectedRows = await _records.DropJsonKeyAsync(projectId, column, ct);
        await _audit.LogAsync("dataset.column_deleted", "DatasetSchema", schemaRes.Value!.Id.ToString(), projectId, new
        {
            column,
            affectedRows
        }, ct);

        return Result.Success();
    }

    private async Task<IReadOnlyList<ColumnDefinition>> GetColumnsAsync(Project project, CancellationToken ct)
    {
        var schema = project.CurrentSchemaId.HasValue
            ? await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
            : await _schemas.GetLatestAsync(project.Id, ct);
        return schema?.GetColumns() ?? [];
    }

    private async Task<IReadOnlyList<ColumnDefinition>> GetColumnsForQueryAsync(Project project, Guid? sourceId, CancellationToken ct)
    {
        if (sourceId.HasValue)
        {
            var source = await _sources.GetByIdAsync(sourceId.Value, ct);
            if (source is not null && source.ProjectId == project.Id)
            {
                var srcCols = source.GetColumns();
                if (srcCols.Count > 0)
                    return srcCols;
            }
        }
        return await GetColumnsAsync(project, ct);
    }
}
