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

public sealed class SplitService : ISplitService
{
    private readonly IProjectRepository _projects;
    private readonly IDatasetRecordRepository _records;
    private readonly IFilterRunRepository _filterRuns;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IValidator<SplitRequest> _validator;

    public SplitService(
        IProjectRepository projects,
        IDatasetRecordRepository records,
        IFilterRunRepository filterRuns,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit,
        IValidator<SplitRequest> validator)
    {
        _projects = projects;
        _records = records;
        _filterRuns = filterRuns;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
        _validator = validator;
    }

    public async Task<Result<SplitResultDto>> SplitAsync(SplitRequest request, CancellationToken ct = default)
    {
        var validation = await _validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Result<SplitResultDto>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, request.ProjectId, ct);
        if (projResult.IsFailure)
            return Result<SplitResultDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var all = await _records.ListAllByProjectAsync(request.ProjectId, ct: ct);
        if (all.Count == 0)
            return Result<SplitResultDto>.Success(new SplitResultDto(0, 0, 0, 0));

        var input = all.Select(r => new ProcessingRecord
        {
            Id = r.Id,
            Values = RecordData.Deserialize(r.DataJson),
            ContentHash = r.ContentHash
        }).ToList();

        var assignments = DatasetSplitter.Assign(
            input,
            request.TrainRatio,
            request.ValidationRatio,
            request.TestRatio,
            request.Seed,
            string.IsNullOrWhiteSpace(request.StratifyColumn) ? null : request.StratifyColumn.Trim());

        var now = _clock.UtcNow;
        var train = 0;
        var val = 0;
        var test = 0;
        var modified = 0;

        foreach (var rec in all)
        {
            var newSplit = assignments.TryGetValue(rec.Id, out var s) ? s : DataSplit.Train;
            if (rec.Split != newSplit)
            {
                rec.Split = newSplit;
                rec.UpdatedAt = now;
                rec.UpdatedById = _currentUser.UserId;
                _records.Update(rec);
                modified++;
            }

            switch (newSplit)
            {
                case DataSplit.Train: train++; break;
                case DataSplit.Validation: val++; break;
                case DataSplit.Test: test++; break;
            }
        }

        await _filterRuns.AddAsync(new FilterRun
        {
            ProjectId = project.Id,
            Kind = FilterRunKind.Split,
            PipelineJson = JsonSerializer.Serialize(request, ResearchOptions.JsonOptions),
            InputCount = all.Count,
            OutputCount = all.Count,
            RemovedCount = 0,
            ModifiedCount = modified,
            CreatedById = _currentUser.UserId!.Value,
            CreatedAt = now
        }, ct);

        project.UpdatedAt = now;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("dataset.split", "Project", project.Id.ToString(), project.Id, new
        {
            total = all.Count,
            train,
            validation = val,
            test,
            seed = request.Seed,
            stratifyColumn = request.StratifyColumn
        }, ct);

        return Result<SplitResultDto>.Success(new SplitResultDto(all.Count, train, val, test));
    }
}
