using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Persistence.Repositories;

public sealed class FilterRunRepository : IFilterRunRepository
{
    private readonly AppDbContext _db;
    public FilterRunRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(FilterRun run, CancellationToken ct = default)
        => await _db.FilterRuns.AddAsync(run, ct);

    public async Task<IReadOnlyList<FilterRun>> ListByProjectAsync(Guid projectId, int limit = 50, CancellationToken ct = default)
        => await _db.FilterRuns.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.CreatedAt)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(ct);
}

public sealed class QualityReportRepository : IQualityReportRepository
{
    private readonly AppDbContext _db;
    public QualityReportRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(QualityReport report, CancellationToken ct = default)
        => await _db.QualityReports.AddAsync(report, ct);

    public Task<QualityReport?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.QualityReports.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<IReadOnlyList<QualityReport>> ListByProjectAsync(Guid projectId, int limit = 30, CancellationToken ct = default)
        => await _db.QualityReports.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.CreatedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(ct);
}

public sealed class DatasetVersionRepository : IDatasetVersionRepository
{
    private readonly AppDbContext _db;
    public DatasetVersionRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(DatasetVersion version, CancellationToken ct = default)
        => await _db.DatasetVersions.AddAsync(version, ct);

    public Task<DatasetVersion?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.DatasetVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id, ct);

    public async Task<IReadOnlyList<DatasetVersion>> ListByProjectAsync(Guid projectId, CancellationToken ct = default)
        => await _db.DatasetVersions.AsNoTracking()
            .Where(v => v.ProjectId == projectId)
            .OrderByDescending(v => v.Number)
            .ToListAsync(ct);

    public async Task<int> GetNextVersionNumberAsync(Guid projectId, CancellationToken ct = default)
    {
        var max = await _db.DatasetVersions.AsNoTracking()
            .Where(v => v.ProjectId == projectId)
            .Select(v => (int?)v.Number)
            .MaxAsync(ct);
        return (max ?? 0) + 1;
    }
}

public sealed class ExportRepository : IExportRepository
{
    private readonly AppDbContext _db;
    public ExportRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(DatasetExport export, CancellationToken ct = default)
        => await _db.DatasetExports.AddAsync(export, ct);

    public Task<DatasetExport?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.DatasetExports.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);

    public async Task<IReadOnlyList<DatasetExport>> ListByProjectAsync(Guid projectId, CancellationToken ct = default)
        => await _db.DatasetExports.AsNoTracking()
            .Where(e => e.ProjectId == projectId)
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync(ct);
}

public sealed class AuditLogRepository : IAuditLogRepository
{
    private readonly AppDbContext _db;
    public AuditLogRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(AuditLog log, CancellationToken ct = default)
        => await _db.AuditLogs.AddAsync(log, ct);

    public async Task<PagedResult<AuditLog>> QueryAsync(AuditLogQuery query, CancellationToken ct = default)
    {
        var q = _db.AuditLogs.AsNoTracking().AsQueryable();

        if (query.UserId.HasValue)
            q = q.Where(a => a.UserId == query.UserId.Value);
        if (query.ProjectId.HasValue)
            q = q.Where(a => a.ProjectId == query.ProjectId.Value);
        if (!string.IsNullOrWhiteSpace(query.Action))
            q = q.Where(a => EF.Functions.ILike(a.Action, $"%{query.Action.Trim()}%"));
        if (!string.IsNullOrWhiteSpace(query.EntityType))
            q = q.Where(a => a.EntityType == query.EntityType.Trim());
        if (query.From.HasValue)
            q = q.Where(a => a.Timestamp >= query.From.Value.ToUniversalTime());
        if (query.To.HasValue)
            q = q.Where(a => a.Timestamp <= query.To.Value.ToUniversalTime());

        var total = await q.CountAsync(ct);
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);

        var items = await q
            .OrderByDescending(a => a.Timestamp)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResult<AuditLog>
        {
            Items = items,
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<IReadOnlyList<AuditLog>> ListRecentAsync(Guid? ownerId, int count = 10, CancellationToken ct = default)
    {
        var q = _db.AuditLogs.AsNoTracking().AsQueryable();
        if (ownerId.HasValue)
            q = q.Where(a => a.UserId == ownerId.Value);

        return await q
            .OrderByDescending(a => a.Timestamp)
            .Take(Math.Clamp(count, 1, 100))
            .ToListAsync(ct);
    }
}

public sealed class ApiUsageRepository : IApiUsageRepository
{
    private readonly AppDbContext _db;
    public ApiUsageRepository(AppDbContext db) => _db = db;

    public async Task AddAsync(ApiUsage usage, CancellationToken ct = default)
        => await _db.ApiUsages.AddAsync(usage, ct);

    public async Task<IReadOnlyList<ApiUsage>> ListRecentAsync(
        Guid? userId,
        int days = 30,
        int limit = 200,
        CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 365));
        var q = _db.ApiUsages.AsNoTracking().Where(u => u.Timestamp >= cutoff);
        if (userId.HasValue)
            q = q.Where(u => u.UserId == userId.Value);

        return await q
            .OrderByDescending(u => u.Timestamp)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync(ct);
    }
}
