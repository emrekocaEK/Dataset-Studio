using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Persistence.Repositories;

public sealed class ProjectRepository : IProjectRepository
{
    private readonly AppDbContext _db;

    public ProjectRepository(AppDbContext db) => _db = db;

    public Task<Project?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.Projects.FirstOrDefaultAsync(p => p.Id == id, ct);

    public async Task<IReadOnlyList<Project>> ListAsync(
        Guid? ownerId,
        bool includeArchived = false,
        string? search = null,
        CancellationToken ct = default)
    {
        var q = _db.Projects.AsNoTracking().AsQueryable();

        if (ownerId.HasValue)
            q = q.Where(p => p.OwnerId == ownerId.Value);

        if (!includeArchived)
            q = q.Where(p => !p.IsArchived);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            q = q.Where(p => EF.Functions.ILike(p.Name, pattern)
                             || (p.Topic != null && EF.Functions.ILike(p.Topic, pattern))
                             || (p.Description != null && EF.Functions.ILike(p.Description, pattern)));
        }

        return await q.OrderByDescending(p => p.UpdatedAt).ToListAsync(ct);
    }

    public Task<int> CountAsync(Guid? ownerId, bool includeArchived = false, CancellationToken ct = default)
    {
        var q = _db.Projects.AsNoTracking().AsQueryable();
        if (ownerId.HasValue)
            q = q.Where(p => p.OwnerId == ownerId.Value);
        if (!includeArchived)
            q = q.Where(p => !p.IsArchived);
        return q.CountAsync(ct);
    }

    public async Task AddAsync(Project project, CancellationToken ct = default)
        => await _db.Projects.AddAsync(project, ct);

    public void Update(Project project) => _db.Projects.Update(project);

    public void Remove(Project project) => _db.Projects.Remove(project);
}

public sealed class SchemaRepository : ISchemaRepository
{
    private readonly AppDbContext _db;

    public SchemaRepository(AppDbContext db) => _db = db;

    public Task<DatasetSchema?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.DatasetSchemas.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);

    public Task<DatasetSchema?> GetLatestAsync(Guid projectId, CancellationToken ct = default)
        => _db.DatasetSchemas.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.Version)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<DatasetSchema>> ListByProjectAsync(Guid projectId, CancellationToken ct = default)
        => await _db.DatasetSchemas.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderByDescending(s => s.Version)
            .ToListAsync(ct);

    public Task<bool> ExistsAsync(Guid schemaId, Guid? projectId = null, CancellationToken ct = default)
        => _db.DatasetSchemas.AsNoTracking()
            .AnyAsync(s => s.Id == schemaId && (!projectId.HasValue || s.ProjectId == projectId.Value), ct);

    public async Task AddAsync(DatasetSchema schema, CancellationToken ct = default)
        => await _db.DatasetSchemas.AddAsync(schema, ct);
}
