using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.ValueObjects;
using FluentValidation;

namespace DatasetStudio.Application.Services;

public sealed class ProjectService : IProjectService
{
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly IDatasetRecordRepository _records;
    private readonly IRawRecordRepository _rawRecords;
    private readonly ISourceRepository _sources;
    private readonly IResearchJobRepository _jobs;
    private readonly IDatasetCandidateRepository _candidates;
    private readonly IDatasetVersionRepository _versions;
    private readonly IExportRepository _exports;
    private readonly SchemaService _schemaService;
    private readonly IUnitOfWork _uow;
    private readonly ICurrentUser _currentUser;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IValidator<CreateProjectRequest> _createValidator;
    private readonly IValidator<UpdateProjectRequest> _updateValidator;

    public ProjectService(
        IProjectRepository projects,
        ISchemaRepository schemas,
        IDatasetRecordRepository records,
        IRawRecordRepository rawRecords,
        ISourceRepository sources,
        IResearchJobRepository jobs,
        IDatasetCandidateRepository candidates,
        IDatasetVersionRepository versions,
        IExportRepository exports,
        SchemaService schemaService,
        IUnitOfWork uow,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogger audit,
        IValidator<CreateProjectRequest> createValidator,
        IValidator<UpdateProjectRequest> updateValidator)
    {
        _projects = projects;
        _schemas = schemas;
        _records = records;
        _rawRecords = rawRecords;
        _sources = sources;
        _jobs = jobs;
        _candidates = candidates;
        _versions = versions;
        _exports = exports;
        _schemaService = schemaService;
        _uow = uow;
        _currentUser = currentUser;
        _clock = clock;
        _audit = audit;
        _createValidator = createValidator;
        _updateValidator = updateValidator;
    }

    public async Task<Result<IReadOnlyList<ProjectSummaryDto>>> ListAsync(
        bool includeArchived = false,
        string? search = null,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<ProjectSummaryDto>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        Guid? ownerFilter = _currentUser.IsAdmin ? null : userResult.Value;
        var list = await _projects.ListAsync(ownerFilter, includeArchived, search, ct);

        var result = new List<ProjectSummaryDto>(list.Count);
        foreach (var p in list)
        {
            var recordCount = await _records.CountAsync(projectId: p.Id, ct: ct);
            var jobCount = (await _jobs.ListAsync(ownerFilter, p.Id, limit: 500, ct: ct)).Count;
            var versionCount = (await _versions.ListByProjectAsync(p.Id, ct)).Count;
            var schema = p.CurrentSchemaId.HasValue
                ? await _schemas.GetByIdAsync(p.CurrentSchemaId.Value, ct)
                : await _schemas.GetLatestAsync(p.Id, ct);
            var colCount = schema?.GetColumns().Count ?? 0;

            result.Add(new ProjectSummaryDto(
                p.Id,
                p.Name,
                p.Description,
                p.Topic,
                p.OwnerId,
                p.IsArchived,
                p.CreatedAt,
                p.UpdatedAt,
                recordCount,
                jobCount,
                versionCount,
                colCount));
        }

        return Result<IReadOnlyList<ProjectSummaryDto>>.Success(result);
    }

    public async Task<Result<ProjectDetailDto>> GetDetailAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<ProjectDetailDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        return Result<ProjectDetailDto>.Success(await BuildDetailAsync(projResult.Value!, ct));
    }

    public async Task<Result<ProjectDetailDto>> CreateAsync(CreateProjectRequest request, CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<ProjectDetailDto>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var validation = await _createValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Result<ProjectDetailDto>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var now = _clock.UtcNow;
        var project = new Project
        {
            Name = request.Name.Trim(),
            Description = request.Description?.Trim(),
            Topic = request.Topic?.Trim(),
            OwnerId = userResult.Value,
            CreatedAt = now,
            UpdatedAt = now
        };

        var schema = new DatasetSchema
        {
            ProjectId = project.Id,
            Version = 1,
            CreatedAt = now
        };
        var normalizedCols = request.Columns.Select(c => new ColumnDefinition
        {
            Name = c.Name.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name.Trim() : c.DisplayName.Trim(),
            DataType = c.DataType,
            Required = c.Required,
            Description = c.Description?.Trim(),
            Selector = c.Selector?.Trim(),
            AllowedValues = c.AllowedValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        }).ToList();
        schema.SetColumns(normalizedCols);

        await _uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await _projects.AddAsync(project, innerCt);
            await _uow.SaveChangesAsync(innerCt);

            await _schemas.AddAsync(schema, innerCt);
            await _uow.SaveChangesAsync(innerCt);

            project.CurrentSchemaId = schema.Id;
            _projects.Update(project);
            await _uow.SaveChangesAsync(innerCt);
        }, ct);

        await _audit.LogAsync("project.created", "Project", project.Id.ToString(), project.Id, new
        {
            name = project.Name,
            columnCount = normalizedCols.Count
        }, ct);

        return Result<ProjectDetailDto>.Success(await BuildDetailAsync(project, ct));
    }

    public async Task<Result<ProjectDetailDto>> UpdateAsync(Guid projectId, UpdateProjectRequest request, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<ProjectDetailDto>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var validation = await _updateValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return Result<ProjectDetailDto>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var project = projResult.Value!;
        project.Name = request.Name.Trim();
        project.Description = request.Description?.Trim();
        project.Topic = request.Topic?.Trim();
        project.IsArchived = request.IsArchived;
        project.UpdatedAt = _clock.UtcNow;

        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("project.updated", "Project", project.Id.ToString(), project.Id, new
        {
            name = project.Name,
            isArchived = project.IsArchived
        }, ct);

        return Result<ProjectDetailDto>.Success(await BuildDetailAsync(project, ct));
    }

    public async Task<Result> DeleteAsync(Guid projectId, CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        var project = projResult.Value!;
        var name = project.Name;

        // Delete ResearchJobs FIRST so FK_ResearchJobs_DatasetSchemas_SchemaId (RESTRICT) never blocks project deletion.
        var projectJobs = await _jobs.ListAsync(null, projectId, limit: 1000, ct: ct);
        foreach (var j in projectJobs.Where(x => x.Status == Domain.Enums.ResearchJobStatus.Running))
        {
            await _jobs.RequestActionAsync(j.Id, Domain.Enums.RequestedAction.Stop, ct);
        }
        await _jobs.DeleteByProjectAsync(projectId, ct);
        await _candidates.DeleteByProjectAsync(projectId, ct);

        _projects.Remove(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("project.deleted", "Project", projectId.ToString(), null, new { name }, ct);
        return Result.Success();
    }

    public async Task<Result<DatasetSchema>> UpdateSchemaAsync(
        Guid projectId,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken ct = default)
    {
        var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId, ct);
        if (projResult.IsFailure)
            return Result<DatasetSchema>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

        return await _schemaService.CreateNextVersionAsync(projResult.Value!, columns, ct);
    }

    private async Task<ProjectDetailDto> BuildDetailAsync(Project project, CancellationToken ct)
    {
        var schema = project.CurrentSchemaId.HasValue
            ? await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
            : await _schemas.GetLatestAsync(project.Id, ct);

        var columns = schema?.GetColumns() ?? [];
        var recordCount = await _records.CountAsync(projectId: project.Id, ct: ct);
        var rawRecordCount = await _rawRecords.CountByProjectAsync(project.Id, ct);
        var sourceCount = await _sources.CountAsync(projectId: project.Id, ct: ct);
        var jobCount = (await _jobs.ListAsync(null, project.Id, limit: 500, ct: ct)).Count;
        var versionCount = (await _versions.ListByProjectAsync(project.Id, ct)).Count;
        var exportCount = (await _exports.ListByProjectAsync(project.Id, ct)).Count;

        return new ProjectDetailDto(
            project.Id,
            project.Name,
            project.Description,
            project.Topic,
            project.OwnerId,
            project.IsArchived,
            project.CreatedAt,
            project.UpdatedAt,
            schema?.Id,
            schema?.Version ?? 0,
            columns,
            recordCount,
            rawRecordCount,
            sourceCount,
            jobCount,
            versionCount,
            exportCount);
    }
}
