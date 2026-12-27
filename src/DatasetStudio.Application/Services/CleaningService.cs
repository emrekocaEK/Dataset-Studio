using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using FluentValidation;

namespace DatasetStudio.Application.Services;

public sealed class CleaningService : ICleaningService
{
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly IDatasetRecordRepository _records;
    private readonly IFilterRunRepository _filterRuns;
    private readonly IVersionService _versionService;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IValidator<IReadOnlyList<CleaningStep>> _validator;

    public CleaningService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        IFilterRunRepository filterRuns,
        IVersionService versionService,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit,
        IValidator<IReadOnlyList<CleaningStep>> validator)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
        _filterRuns = filterRuns;
        _versionService = versionService;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
        _validator = validator;
    }

    public async Task<Result<CleaningResultDto>> PreviewAsync(
        Guid projectId,
        IReadOnlyList<CleaningStep> steps,
        int limit = 200,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<CleaningResultDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var validation = await _validator.ValidateAsync(steps, ct);
        if (!validation.IsValid)
            return Result<CleaningResultDto>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var project = projResult.Value!;
        var columns = await GetColumnsAsync(project, ct);
        var allRecords = await _records.ListAllByProjectAsync(projectId, ct: ct);

        var input = allRecords.Select(r => new ProcessingRecord
        {
            Id = r.Id,
            Values = RecordData.Deserialize(r.DataJson),
            ContentHash = r.ContentHash
        }).ToList();

        var outcome = CleaningEngine.Run(input, steps, columns);

        var previewRows = outcome.Rows
            .OrderByDescending(r => r.Action is "remove" or "modify" or "duplicate")
            .Take(Math.Clamp(limit, 1, 500))
            .ToList();

        return Result<CleaningResultDto>.Success(new CleaningResultDto(
            input.Count,
            outcome.Kept.Count,
            outcome.RemovedIds.Count,
            outcome.ModifiedIds.Count,
            outcome.DuplicateOf.Count,
            null,
            previewRows));
    }

    public async Task<Result<CleaningResultDto>> ApplyAsync(
        Guid projectId,
        IReadOnlyList<CleaningStep> steps,
        bool createVersionFirst = true,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<CleaningResultDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var validation = await _validator.ValidateAsync(steps, ct);
        if (!validation.IsValid)
            return Result<CleaningResultDto>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var project = projResult.Value!;
        Guid? versionBeforeId = null;
        if (createVersionFirst)
        {
            var versionRes = await _versionService.CreateVersionAsync(projectId, "Auto-snapshot before cleaning", ct);
            if (versionRes.IsFailure)
                return Result<CleaningResultDto>.Failure(versionRes.ErrorCode!, versionRes.ErrorMessage!);
            versionBeforeId = versionRes.Value!.Id;
        }

        var columns = await GetColumnsAsync(project, ct);
        var existing = await _records.ListAllByProjectAsync(projectId, ct: ct);
        var existingById = existing.ToDictionary(r => r.Id);

        var input = existing.Select(r => new ProcessingRecord
        {
            Id = r.Id,
            Values = RecordData.Deserialize(r.DataJson),
            ContentHash = r.ContentHash
        }).ToList();

        var outcome = CleaningEngine.Run(input, steps, columns);
        var now = _clock.UtcNow;
        var userId = _currentUser.UserId!.Value;

        if (outcome.RemovedIds.Count > 0)
        {
            await _records.DeleteByIdsAsync(projectId, outcome.RemovedIds, ct);
        }

        foreach (var kept in outcome.Kept)
        {
            if (!existingById.TryGetValue(kept.Id, out var entity))
                continue;

            var modified = outcome.ModifiedIds.Contains(kept.Id);
            if (modified || entity.IsDuplicate || entity.DuplicateOfId is not null)
            {
                entity.DataJson = RecordData.Serialize(kept.Values);
                entity.ContentHash = RecordData.ComputeContentHash(kept.Values);
                entity.IsDuplicate = false;
                entity.DuplicateOfId = null;
                entity.UpdatedAt = now;
                entity.UpdatedById = userId;
                _records.Update(entity);
            }
        }

        foreach (var (dupId, firstId) in outcome.DuplicateOf)
        {
            if (!existingById.TryGetValue(dupId, out var entity))
                continue;

            if (!entity.IsDuplicate || entity.DuplicateOfId != firstId)
            {
                entity.IsDuplicate = true;
                entity.DuplicateOfId = firstId;
                entity.UpdatedAt = now;
                entity.UpdatedById = userId;
                _records.Update(entity);
            }
        }

        var kind = steps.Any(s => string.Equals(s.Kind, "dedupe", StringComparison.OrdinalIgnoreCase)) &&
                   steps.All(s => string.Equals(s.Kind, "dedupe", StringComparison.OrdinalIgnoreCase))
            ? FilterRunKind.Dedupe
            : FilterRunKind.Clean;

        var run = new FilterRun
        {
            ProjectId = projectId,
            Kind = kind,
            PipelineJson = JsonSerializer.Serialize(steps, ResearchOptions.JsonOptions),
            InputCount = input.Count,
            OutputCount = outcome.Kept.Count,
            RemovedCount = outcome.RemovedIds.Count,
            ModifiedCount = outcome.ModifiedIds.Count,
            CreatedById = userId,
            VersionBeforeId = versionBeforeId,
            CreatedAt = now
        };
        await _filterRuns.AddAsync(run, ct);

        project.UpdatedAt = now;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("dataset.cleaned", "Project", projectId.ToString(), projectId, new
        {
            kind = kind.ToString(),
            steps = steps.Count,
            input = input.Count,
            output = outcome.Kept.Count,
            removed = outcome.RemovedIds.Count,
            modified = outcome.ModifiedIds.Count,
            duplicates = outcome.DuplicateOf.Count,
            versionBeforeId
        }, ct);

        var previewRows = outcome.Rows
            .OrderByDescending(r => r.Action is "remove" or "modify" or "duplicate")
            .Take(200)
            .ToList();

        return Result<CleaningResultDto>.Success(new CleaningResultDto(
            input.Count,
            outcome.Kept.Count,
            outcome.RemovedIds.Count,
            outcome.ModifiedIds.Count,
            outcome.DuplicateOf.Count,
            versionBeforeId,
            previewRows));
    }

    public async Task<Result<IReadOnlyList<FilterRun>>> ListRunsAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<IReadOnlyList<FilterRun>>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var runs = await _filterRuns.ListByProjectAsync(projectId, ct: ct);
        return Result<IReadOnlyList<FilterRun>>.Success(runs);
    }

    private async Task<IReadOnlyList<ColumnDefinition>> GetColumnsAsync(Project project, CancellationToken ct)
    {
        var schema = project.CurrentSchemaId.HasValue
            ? await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
            : await _schemas.GetLatestAsync(project.Id, ct);
        return schema?.GetColumns() ?? [];
    }
}
