using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Abstractions;

public interface ICurrentUser
{
    Guid? UserId { get; }
    string? UserName { get; }
    bool IsAdmin { get; }
    string? IpAddress { get; }
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public interface IAppPaths
{
    string DataRoot { get; }
    string RawDir { get; }
    string UploadsDir { get; }
    string ExportsDir { get; }
    string VersionsDir { get; }
    string KeysDir { get; }
    string LogsDir { get; }
    string ConfigFile { get; }
    string InstanceFile { get; }
}

public interface IDatabaseState
{
    bool IsReady { get; }
    string? LastError { get; }
    Task WaitUntilReadyAsync(CancellationToken ct = default);
    Task<bool> ReinitializeAsync(CancellationToken ct = default);
}

public interface IConnectionStringProvider
{
    string? Current { get; }
    string Source { get; }
    Task SaveAsync(string connectionString, CancellationToken ct = default);
    Task<(bool Ok, string? Error, bool DatabaseMissing)> TestAsync(string connectionString, CancellationToken ct = default);
}

public interface IAuditLogger
{
    Task LogAsync(
        string action,
        string entityType,
        string? entityId = null,
        Guid? projectId = null,
        object? details = null,
        CancellationToken ct = default);

    Task LogAsActorAsync(
        Guid? userId,
        string userName,
        bool isSystem,
        string action,
        string entityType,
        string? entityId = null,
        Guid? projectId = null,
        object? details = null,
        CancellationToken ct = default);
}

public static class StorageCategories
{
    public const string Raw = "raw";
    public const string Uploads = "uploads";
    public const string Exports = "exports";
    public const string Versions = "versions";
}

public interface IFileStorage
{
    Task<string> SaveAsync(string category, string relativeName, Stream content, CancellationToken ct = default);
    Stream OpenRead(string relativePath);
    bool Exists(string relativePath);
    void Delete(string relativePath);
    string GetFullPath(string relativePath);
}

public sealed record ProviderCredentialStatus(
    ProviderKind Provider,
    bool IsConfigured,
    string Source, // "Database" | "Environment" | "None"
    string? MaskedKey,
    DateTimeOffset? UpdatedAt);

public interface ICredentialStore
{
    Task<string?> GetKeyAsync(Guid userId, ProviderKind provider, CancellationToken ct = default);
    Task SetKeyAsync(Guid userId, ProviderKind provider, string plainKey, CancellationToken ct = default);
    Task RemoveKeyAsync(Guid userId, ProviderKind provider, CancellationToken ct = default);
    Task<IReadOnlyList<ProviderCredentialStatus>> GetStatusAsync(Guid userId, CancellationToken ct = default);
}

public interface ISettingsStore
{
    Task<string?> GetAsync(string key, Guid? userId = null, CancellationToken ct = default);
    Task SetAsync(string key, string value, Guid? userId = null, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(Guid? userId = null, CancellationToken ct = default);
}

public interface IResearchProgressNotifier
{
    Task ProgressAsync(JobProgressDto progress, CancellationToken ct = default);
    Task EventAsync(JobEventDto evt, CancellationToken ct = default);
    Task StatusAsync(JobStatusDto status, CancellationToken ct = default);
    Task DashboardChangedAsync(Guid userId, CancellationToken ct = default);
}
