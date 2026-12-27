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
    private readonly IQualityReportRepository _reports;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;

    public QualityService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        IQualityReportRepository reports,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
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
        var input = all.Select(r => new ProcessingRecord
        {
            Id = r.Id,
            Values = RecordData.Deserialize(r.DataJson),
            ContentHash = r.ContentHash
        }).ToList();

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
