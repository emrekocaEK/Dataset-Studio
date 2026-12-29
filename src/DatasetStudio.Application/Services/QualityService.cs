using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Services;

public sealed class QualityService : IQualityService
{
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly IDatasetRecordRepository _records;
    private readonly ISourceRepository _sources;
    private readonly IQualityReportRepository _reports;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;

    public QualityService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        ISourceRepository sources,
        IQualityReportRepository reports,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
        _sources = sources;
        _reports = reports;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
    }

    public async Task<Result<QualityReportDto>> GenerateReportAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<QualityReportDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var schema = project.CurrentSchemaId.HasValue
            ? await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
            : await _schemas.GetLatestAsync(projectId, ct);
        var columns = schema?.GetColumns() ?? [];

        var all = await _records.ListAllByProjectAsync(projectId, ct: ct);
        if (all.Count == 0)
            return Result<QualityReportDto>.Validation(["Henüz veri kaydı bulunmuyor. Önce veri toplayın veya dosya yükleyin."]);

        var input = all.Select(r => new ProcessingRecord
        {
            Id = r.Id,
            Values = RecordData.Deserialize(r.DataJson),
            ContentHash = r.ContentHash
        }).ToList();

        if (columns.Count == 0)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var derivedKeys = input.SelectMany(r => r.Values.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(100);
            columns = derivedKeys.Select(k => new ColumnDefinition
            {
                Name = k,
                DisplayName = Domain.Rules.ColumnNameSanitizer.ToDisplayName(k, k),
                DataType = ColumnTypeInferrer.InferType(input.Take(50).Select(r => r.Values.TryGetValue(k, out var v) ? v : null))
            }).ToList();
            if (columns.Count == 0)
                return Result<QualityReportDto>.Validation(["Henüz veri kaydı veya şema sütunu bulunmuyor. Önce veri toplayın veya dosya yükleyin."]);
        }

        var dto = QualityAnalyzer.Analyze(input, columns, matrixRows: 100);
        var now = _clock.UtcNow;

        var entity = new QualityReport
        {
            ProjectId = projectId,
            RecordCount = dto.RecordCount,
            DuplicateCount = dto.DuplicateCount,
            OverallScore = dto.OverallScore,
            CreatedById = _currentUser.UserId!.Value,
            CreatedAt = now
        };
        dto.Id = entity.Id;
        dto.ProjectId = projectId;
        dto.CreatedAt = now;
        entity.ReportJson = JsonSerializer.Serialize(dto, ResearchOptions.JsonOptions);

        await _reports.AddAsync(entity, ct);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("quality.generated", "QualityReport", entity.Id.ToString(), projectId, new
        {
            recordCount = dto.RecordCount,
            duplicateCount = dto.DuplicateCount,
            overallScore = dto.OverallScore
        }, ct);

        return Result<QualityReportDto>.Success(dto);
    }

    public async Task<Result<QualityReportDto>> GetReportAsync(Guid reportId, CancellationToken ct = default)
    {
        var report = await _reports.GetByIdAsync(reportId, ct);
        if (report is null)
            return Result<QualityReportDto>.Failure(ErrorCodes.NotFound, "Quality report not found.");

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, report.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<QualityReportDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var dto = DeserializeReport(report);
        return Result<QualityReportDto>.Success(dto);
    }

    public async Task<Result<IReadOnlyList<QualityReportDto>>> ListReportsAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<IReadOnlyList<QualityReportDto>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var reports = await _reports.ListByProjectAsync(projectId, ct: ct);
        return Result<IReadOnlyList<QualityReportDto>>.Success(reports.Select(DeserializeReport).ToList());
    }

    public async Task<Result<IReadOnlyList<CollectedDatasetSummaryDto>>> GetProjectSuitabilityAsync(
        Guid projectId,
        bool forceRecompute = false,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<IReadOnlyList<CollectedDatasetSummaryDto>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        Guid? ownerFilter = _currentUser.IsAdmin ? null : _currentUser.UserId;
        var completedSources = await _sources.ListCompletedDatasetsAsync(ownerFilter, projectId, ct);

        var results = new List<CollectedDatasetSummaryDto>(completedSources.Count);
        var dirty = false;

        foreach (var s in completedSources)
        {
            var cols = s.GetColumns();
            var suitability = forceRecompute ? null : DatasetSuitabilityAnalyzer.Deserialize(s.SuitabilityJson);

            if (suitability is null || cols.Count == 0)
            {
                var sampleEntities = await _records.ListBySourceAsync(projectId, s.Id, maxRows: 5000, ct);
                var sampleDicts = sampleEntities.Select(r => RecordData.Deserialize(r.DataJson)).ToList();

                if (cols.Count == 0 && sampleDicts.Count > 0)
                {
                    var keys = sampleDicts.SelectMany(d => d.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
                    cols = keys.Select(k => new ColumnDefinition
                    {
                        Name = k,
                        DisplayName = Domain.Rules.ColumnNameSanitizer.ToDisplayName(k, k),
                        DataType = ColumnTypeInferrer.InferType(sampleDicts.Take(100).Select(d => d.TryGetValue(k, out var v) ? v : null))
                    }).ToList();
                }

                suitability = DatasetSuitabilityAnalyzer.Analyze(s, project.Topic, cols, sampleDicts, s.RecordCount);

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
                project.Name,
                project.Topic,
                sourceDto,
                cols,
                suitability,
                s.CreatedAt));
        }

        if (dirty)
            await _uow.SaveChangesAsync(ct);

        return Result<IReadOnlyList<CollectedDatasetSummaryDto>>.Success(
            results.OrderByDescending(r => r.Suitability.SuitabilityScore).ToList());
    }

    private static QualityReportDto DeserializeReport(QualityReport report)
    {
        var dto = JsonSerializer.Deserialize<QualityReportDto>(report.ReportJson, ResearchOptions.JsonOptions)
                  ?? new QualityReportDto();
        dto.Id = report.Id;
        dto.ProjectId = report.ProjectId;
        dto.CreatedAt = report.CreatedAt;
        return dto;
    }
}
