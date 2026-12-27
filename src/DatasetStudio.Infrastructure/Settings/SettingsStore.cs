using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Infrastructure.Settings;

public sealed class SettingsStore : ISettingsStore
{
    private readonly AppDbContext _db;

    public SettingsStore(AppDbContext db)
    {
        _db = db;
    }

    public async Task<string?> GetAsync(string key, Guid? userId = null, CancellationToken ct = default)
    {
        var setting = await _db.AppSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == key && x.UserId == userId, ct);

        return setting?.Value;
    }

    public async Task SetAsync(string key, string value, Guid? userId = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var existing = await _db.AppSettings
            .FirstOrDefaultAsync(x => x.Key == key && x.UserId == userId, ct);

        if (existing is null)
        {
            _db.AppSettings.Add(new AppSetting
            {
                Key = key,
                Value = value,
                UserId = userId,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(Guid? userId = null, CancellationToken ct = default)
    {
        var rows = await _db.AppSettings
            .AsNoTracking()
            .Where(x => x.UserId == userId)
            .ToListAsync(ct);

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            dict[row.Key] = row.Value;
        }

        return dict;
    }
}
