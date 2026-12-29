using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.ValueObjects;
using FluentValidation;

namespace DatasetStudio.Application.Services;

public sealed class SchemaService
{
    private readonly ISchemaRepository _schemas;
    private readonly IProjectRepository _projects;
    private readonly IUnitOfWork _uow;
    private readonly IClock _clock;
    private readonly IAuditLogger _audit;
    private readonly IValidator<IReadOnlyList<ColumnDefinition>> _columnsValidator;

    public SchemaService(
        ISchemaRepository schemas,
        IProjectRepository projects,
        IUnitOfWork uow,
        IClock clock,
        IAuditLogger audit,
        IValidator<IReadOnlyList<ColumnDefinition>> columnsValidator)
    {
        _schemas = schemas;
        _projects = projects;
        _uow = uow;
        _clock = clock;
        _audit = audit;
        _columnsValidator = columnsValidator;
    }

    public async Task<Result<DatasetSchema>> CreateNextVersionAsync(
        Project project,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken ct = default)
    {
        var validation = await _columnsValidator.ValidateAsync(columns, ct);
        if (!validation.IsValid)
            return Result<DatasetSchema>.Validation(validation.Errors.Select(e => e.ErrorMessage).ToList());

        var latest = await _schemas.GetLatestAsync(project.Id, ct);
        var nextVersion = (latest?.Version ?? 0) + 1;

        var normalizedCols = columns.Select(c => new ColumnDefinition
        {
            Name = c.Name.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name.Trim() : c.DisplayName.Trim(),
            DataType = c.DataType,
            Required = c.Required,
            Description = c.Description?.Trim(),
            Selector = c.Selector?.Trim(),
            AllowedValues = c.AllowedValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        }).ToList();

        var schema = new DatasetSchema
        {
            ProjectId = project.Id,
            Version = nextVersion,
            CreatedAt = _clock.UtcNow
        };
        schema.SetColumns(normalizedCols);

        await _schemas.AddAsync(schema, ct);
        // Save the DatasetSchema row FIRST so Project.CurrentSchemaId / ResearchJob.SchemaId never hit FK 23503.
        await _uow.SaveChangesAsync(ct);

        project.CurrentSchemaId = schema.Id;
        project.UpdatedAt = _clock.UtcNow;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);

        await _audit.LogAsync("schema.updated", "DatasetSchema", schema.Id.ToString(), project.Id, new
        {
            version = schema.Version,
            columnCount = normalizedCols.Count,
            columns = normalizedCols.Select(c => c.Name).ToList()
        }, ct);

        return Result<DatasetSchema>.Success(schema);
    }

    public async Task<DatasetSchema> EnsureSchemaExistsAsync(Project project, CancellationToken ct = default)
    {
        if (project.CurrentSchemaId.HasValue && await _schemas.ExistsAsync(project.CurrentSchemaId.Value, project.Id, ct))
        {
            var existing = await _schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct);
            if (existing is not null)
                return existing;
        }

        var latest = await _schemas.GetLatestAsync(project.Id, ct);
        if (latest is not null)
        {
            project.CurrentSchemaId = latest.Id;
            _projects.Update(project);
            await _uow.SaveChangesAsync(ct);
            return latest;
        }

        var schema = new DatasetSchema
        {
            ProjectId = project.Id,
            Version = 1,
            CreatedAt = _clock.UtcNow
        };
        schema.SetColumns([]);

        await _schemas.AddAsync(schema, ct);
        await _uow.SaveChangesAsync(ct);

        project.CurrentSchemaId = schema.Id;
        project.UpdatedAt = _clock.UtcNow;
        _projects.Update(project);
        await _uow.SaveChangesAsync(ct);
        return schema;
    }
}
