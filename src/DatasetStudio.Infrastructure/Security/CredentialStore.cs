using System.Security.Cryptography;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Security;

public sealed class CredentialStore : ICredentialStore
{
    public const string ProtectorPurpose = "DatasetStudio.ApiKeys";

    private readonly AppDbContext _db;
    private readonly IDataProtector _protector;
    private readonly ILogger<CredentialStore> _logger;

    public CredentialStore(
        AppDbContext db,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<CredentialStore> logger)
    {
        _db = db;
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
        _logger = logger;
    }

    public async Task<string?> GetKeyAsync(Guid userId, ProviderKind provider, CancellationToken ct = default)
    {
        var row = await _db.ProviderCredentials
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId && x.Provider == provider, ct);

        if (row is not null && !string.IsNullOrWhiteSpace(row.EncryptedKey))
        {
            try
            {
                var plain = _protector.Unprotect(row.EncryptedKey);
                if (!string.IsNullOrWhiteSpace(plain))
                    return plain;
            }
            catch (CryptographicException ex)
            {
                _logger.LogWarning(ex, "Failed to decrypt stored credential for provider {Provider} and user {UserId}.", provider, userId);
            }
        }

        return GetEnvKey(provider);
    }

    public async Task SetKeyAsync(Guid userId, ProviderKind provider, string plainKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(plainKey))
            throw new ArgumentException("API key cannot be empty.", nameof(plainKey));

        var encrypted = _protector.Protect(plainKey.Trim());
        var now = DateTimeOffset.UtcNow;

        var existing = await _db.ProviderCredentials
            .FirstOrDefaultAsync(x => x.UserId == userId && x.Provider == provider, ct);

        if (existing is null)
        {
            _db.ProviderCredentials.Add(new ProviderCredential
            {
                UserId = userId,
                Provider = provider,
                EncryptedKey = encrypted,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else
        {
            existing.EncryptedKey = encrypted;
            existing.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);
    }

    public async Task RemoveKeyAsync(Guid userId, ProviderKind provider, CancellationToken ct = default)
    {
        var existing = await _db.ProviderCredentials
            .FirstOrDefaultAsync(x => x.UserId == userId && x.Provider == provider, ct);

        if (existing is not null)
        {
            _db.ProviderCredentials.Remove(existing);
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task<IReadOnlyList<ProviderCredentialStatus>> GetStatusAsync(Guid userId, CancellationToken ct = default)
    {
        var rows = await _db.ProviderCredentials
            .AsNoTracking()
            .Where(x => x.UserId == userId)
            .ToListAsync(ct);

        var result = new List<ProviderCredentialStatus>();
        foreach (var provider in Enum.GetValues<ProviderKind>())
        {
            var row = rows.FirstOrDefault(r => r.Provider == provider);
            if (row is not null && !string.IsNullOrWhiteSpace(row.EncryptedKey))
            {
                string? plain = null;
                try
                {
                    plain = _protector.Unprotect(row.EncryptedKey);
                }
                catch (CryptographicException ex)
                {
                    _logger.LogWarning(ex, "Failed to decrypt credential status for provider {Provider}.", provider);
                }

                if (!string.IsNullOrWhiteSpace(plain))
                {
                    result.Add(new ProviderCredentialStatus(provider, true, "Database", MaskKey(plain), row.UpdatedAt));
                    continue;
                }
            }

            var envKey = GetEnvKey(provider);
            if (!string.IsNullOrWhiteSpace(envKey))
            {
                result.Add(new ProviderCredentialStatus(provider, true, "Environment", MaskKey(envKey), null));
            }
            else
            {
                result.Add(new ProviderCredentialStatus(provider, false, "None", null, null));
            }
        }

        return result;
    }

    private static string? GetEnvKey(ProviderKind provider)
    {
        if (provider == ProviderKind.Kaggle)
        {
            var token = Environment.GetEnvironmentVariable("KAGGLE_API_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                return token.Trim();
            var u = Environment.GetEnvironmentVariable("KAGGLE_USERNAME");
            var k = Environment.GetEnvironmentVariable("KAGGLE_KEY");
            if (!string.IsNullOrWhiteSpace(u) && !string.IsNullOrWhiteSpace(k))
                return $"{u.Trim()}:{k.Trim()}";
            return null;
        }

        var varName = provider switch
        {
            ProviderKind.Gemini => "GEMINI_API_KEY",
            ProviderKind.Tavily => "TAVILY_API_KEY",
            ProviderKind.Firecrawl => "FIRECRAWL_API_KEY",
            _ => null
        };

        if (varName is null)
            return null;

        var val = Environment.GetEnvironmentVariable(varName);
        return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
    }

    public static string MaskKey(string key)
    {
        var trimmed = key.Trim();
        return trimmed.Length <= 4
            ? "••••"
            : $"••••{trimmed[^4..]}";
    }
}
