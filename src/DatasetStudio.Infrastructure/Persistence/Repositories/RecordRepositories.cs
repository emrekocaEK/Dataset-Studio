using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DatasetStudio.Infrastructure.Persistence.Repositories;

public sealed class RawRecordRepository : IRawRecordRepository
{
    private readonly AppDbContext _db;

    public RawRecordRepository(AppDbContext db) => _db = db;

    public async Task AddRangeAsync(IEnumerable<RawRecord> records, CancellationToken ct = default)
        => await _db.RawRecords.AddRangeAsync(records, ct);

    public Task<RawRecord?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.RawRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    public Task<int> CountByProjectAsync(Guid projectId, CancellationToken ct = default)
        => _db.RawRecords.AsNoTracking().CountAsync(r => r.ProjectId == projectId, ct);

    public Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default)
        => _db.RawRecords.Where(r => r.ProjectId == projectId).ExecuteDeleteAsync(ct);

    public Task<int> DeleteBySourceAsync(Guid projectId, Guid sourceId, CancellationToken ct = default)
        => _db.RawRecords.Where(r => r.ProjectId == projectId && r.SourceId == sourceId).ExecuteDeleteAsync(ct);
}

public sealed class DatasetRecordRepository : IDatasetRecordRepository
{
    private sealed class CountRow
    {
        public int Value { get; set; }
    }

    private sealed class DailyCountRow
    {
        public DateTime Day { get; set; }
        public int Count { get; set; }
    }

    private readonly AppDbContext _db;

    public DatasetRecordRepository(AppDbContext db) => _db = db;

    public async Task AddRangeAsync(IEnumerable<DatasetRecord> records, CancellationToken ct = default)
        => await _db.DatasetRecords.AddRangeAsync(records, ct);

    public Task<DatasetRecord?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _db.DatasetRecords.FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<PagedResult<DatasetRecord>> QueryGridAsync(RecordGridQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 50_000);
        var offset = (page - 1) * pageSize;

        var where = new StringBuilder("""WHERE "ProjectId" = @p0""");
        var parameters = new List<object> { new NpgsqlParameter("p0", query.ProjectId) };
        var pIndex = 1;

        if (query.SourceId.HasValue)
        {
            where.Append($" AND \"SourceId\" = @p{pIndex}");
            parameters.Add(new NpgsqlParameter($"p{pIndex}", query.SourceId.Value));
            pIndex++;
        }

        if (query.Split.HasValue)
        {
            where.Append($" AND \"Split\" = @p{pIndex}");
            parameters.Add(new NpgsqlParameter($"p{pIndex}", query.Split.Value.ToString()));
            pIndex++;
        }

        if (query.OnlyDuplicates.HasValue)
        {
            where.Append($" AND \"IsDuplicate\" = @p{pIndex}");
            parameters.Add(new NpgsqlParameter($"p{pIndex}", query.OnlyDuplicates.Value));
            pIndex++;
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            where.Append($" AND \"DataJson\"::text ILIKE @p{pIndex}");
            parameters.Add(new NpgsqlParameter($"p{pIndex}", $"%{query.Search.Trim()}%"));
            pIndex++;
        }

        if (query.ColumnFilters is { Count: > 0 })
        {
            foreach (var (col, val) in query.ColumnFilters)
            {
                if (string.IsNullOrWhiteSpace(val) || !DomainValidators.IsValidColumnName(col))
                    continue;

                var colParam = $"p{pIndex++}";
                var valParam = $"p{pIndex++}";
                where.Append($" AND \"DataJson\"->>@{colParam} ILIKE @{valParam}");
                parameters.Add(new NpgsqlParameter(colParam, col));
                parameters.Add(new NpgsqlParameter(valParam, $"%{val.Trim()}%"));
            }
        }

        var countSql = $"""SELECT COUNT(*)::int AS "Value" FROM "DatasetRecords" {where}""";
        var countParams = parameters.Cast<NpgsqlParameter>().Select(p => new NpgsqlParameter(p.ParameterName, p.Value)).ToArray();
        var totalCount = await _db.Database.SqlQueryRaw<int>(countSql, countParams).FirstOrDefaultAsync(ct);

        string orderBy;
        if (DomainValidators.IsValidColumnName(query.SortColumn))
        {
            var sortParam = $"p{pIndex++}";
            var dir = query.SortDesc ? "DESC" : "ASC";
            orderBy = $"\"DataJson\"->>@{sortParam} {dir} NULLS LAST, \"Id\" ASC";
            parameters.Add(new NpgsqlParameter(sortParam, query.SortColumn!));
        }
        else
        {
            orderBy = query.SortDesc ? "\"CreatedAt\" ASC, \"Id\" ASC" : "\"CreatedAt\" DESC, \"Id\" DESC";
        }

        var limitParam = $"p{pIndex++}";
        var offsetParam = $"p{pIndex++}";
        parameters.Add(new NpgsqlParameter(limitParam, pageSize));
        parameters.Add(new NpgsqlParameter(offsetParam, offset));

        var dataSql = $"""
            SELECT * FROM "DatasetRecords"
            {where}
            ORDER BY {orderBy}
            LIMIT @{limitParam} OFFSET @{offsetParam}
            """;

        var items = await _db.DatasetRecords
            .FromSqlRaw(dataSql, parameters.ToArray())
            .AsNoTracking()
            .ToListAsync(ct);

        return new PagedResult<DatasetRecord>
        {
            Items = items,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<IReadOnlyList<DatasetRecord>> ListAllByProjectAsync(
        Guid projectId,
        DataSplit? split = null,
        CancellationToken ct = default)
    {
        var q = _db.DatasetRecords.Where(r => r.ProjectId == projectId);
        if (split.HasValue)
            q = q.Where(r => r.Split == split.Value);
        return await q.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DatasetRecord>> ListBatchAfterAsync(
        Guid projectId,
        Guid? sourceId,
        DataSplit? split,
        DateTimeOffset? afterCreatedAt,
        Guid? afterId,
        int batchSize,
        CancellationToken ct = default)
    {
        var q = _db.DatasetRecords.AsNoTracking().Where(r => r.ProjectId == projectId);
        if (sourceId.HasValue)
            q = q.Where(r => r.SourceId == sourceId.Value);
        if (split.HasValue)
            q = q.Where(r => r.Split == split.Value);
        if (afterCreatedAt.HasValue && afterId.HasValue)
        {
            var ac = afterCreatedAt.Value;
            var aid = afterId.Value;
            q = q.Where(r => r.CreatedAt > ac || (r.CreatedAt == ac && r.Id.CompareTo(aid) > 0));
        }

        return await q
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .Take(Math.Clamp(batchSize, 1, 10_000))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DatasetRecord>> ListBySourceAsync(
        Guid projectId,
        Guid sourceId,
        int maxRows = 50_000,
        CancellationToken ct = default)
    {
        return await _db.DatasetRecords.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.SourceId == sourceId)
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .Take(Math.Clamp(maxRows, 1, 100_000))
            .ToListAsync(ct);
    }

    public IAsyncEnumerable<DatasetRecord> StreamByProjectAsync(
        Guid projectId,
        DataSplit? split = null,
        CancellationToken ct = default)
    {
        var q = _db.DatasetRecords.AsNoTracking().Where(r => r.ProjectId == projectId);
        if (split.HasValue)
            q = q.Where(r => r.Split == split.Value);
        return q.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).AsAsyncEnumerable();
    }

    public Task<int> CountAsync(Guid? ownerId = null, Guid? projectId = null, CancellationToken ct = default)
    {
        var q = _db.DatasetRecords.AsNoTracking().AsQueryable();
        if (ownerId.HasValue)
            q = q.Where(r => r.Project != null && r.Project.OwnerId == ownerId.Value);
        if (projectId.HasValue)
            q = q.Where(r => r.ProjectId == projectId.Value);
        return q.CountAsync(ct);
    }

    public Task<int> DeleteByIdsAsync(Guid projectId, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        => _db.DatasetRecords
            .Where(r => r.ProjectId == projectId && ids.Contains(r.Id))
            .ExecuteDeleteAsync(ct);

    public async Task ReplaceAllForProjectAsync(
        Guid projectId,
        IReadOnlyList<DatasetRecord> newRecords,
        CancellationToken ct = default)
    {
        var ownTx = _db.Database.CurrentTransaction is null;
        await using var tx = ownTx ? await _db.Database.BeginTransactionAsync(ct) : null;

        await _db.DatasetRecords
            .Where(r => r.ProjectId == projectId)
            .ExecuteDeleteAsync(ct);

        const int batchSize = 500;
        for (var i = 0; i < newRecords.Count; i += batchSize)
        {
            var batch = newRecords.Skip(i).Take(batchSize).ToList();
            await _db.DatasetRecords.AddRangeAsync(batch, ct);
            await _db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetSourceUrlsAsync(
        IEnumerable<Guid> rawRecordIds,
        CancellationToken ct = default)
    {
        var idList = rawRecordIds.Distinct().ToList();
        if (idList.Count == 0)
            return new Dictionary<Guid, string>();

        var rows = await _db.RawRecords.AsNoTracking()
            .Where(r => idList.Contains(r.Id) && r.Source != null)
            .Select(r => new { r.Id, r.Source!.Url })
            .ToListAsync(ct);

        return rows.ToDictionary(x => x.Id, x => x.Url);
    }

    public async Task<IReadOnlyDictionary<DateOnly, int>> CountByDayAsync(
        Guid? ownerId,
        int days,
        CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.Date.AddDays(-(Math.Max(1, days) - 1));
        var cutoffUtc = new DateTimeOffset(cutoff, TimeSpan.Zero);

        IReadOnlyList<DailyCountRow> rows;
        if (ownerId.HasValue)
        {
            rows = await _db.Database.SqlQuery<DailyCountRow>($"""
                SELECT (r."CreatedAt" AT TIME ZONE 'UTC')::date AS "Day", COUNT(*)::int AS "Count"
                FROM "DatasetRecords" r
                INNER JOIN "Projects" p ON p."Id" = r."ProjectId"
                WHERE r."CreatedAt" >= {cutoffUtc} AND p."OwnerId" = {ownerId.Value}
                GROUP BY 1
                ORDER BY 1
                """).ToListAsync(ct);
        }
        else
        {
            rows = await _db.Database.SqlQuery<DailyCountRow>($"""
                SELECT (r."CreatedAt" AT TIME ZONE 'UTC')::date AS "Day", COUNT(*)::int AS "Count"
                FROM "DatasetRecords" r
                WHERE r."CreatedAt" >= {cutoffUtc}
                GROUP BY 1
                ORDER BY 1
                """).ToListAsync(ct);
        }

        return rows.ToDictionary(x => DateOnly.FromDateTime(x.Day), x => x.Count);
    }

    public void Update(DatasetRecord record) => _db.DatasetRecords.Update(record);

    public Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default)
        => _db.DatasetRecords.Where(r => r.ProjectId == projectId).ExecuteDeleteAsync(ct);

    public Task<int> DeleteBySourceAsync(Guid projectId, Guid sourceId, CancellationToken ct = default)
        => _db.DatasetRecords.Where(r => r.ProjectId == projectId && r.SourceId == sourceId).ExecuteDeleteAsync(ct);

    public async Task<int> DropJsonKeyAsync(Guid projectId, string column, CancellationToken ct = default)
    {
        if (!DomainValidators.IsValidColumnName(column))
            return 0;

        return await _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "DatasetRecords"
            SET "DataJson" = "DataJson" - {column},
                "UpdatedAt" = now()
            WHERE "ProjectId" = {projectId}
            """, ct);
    }
}
