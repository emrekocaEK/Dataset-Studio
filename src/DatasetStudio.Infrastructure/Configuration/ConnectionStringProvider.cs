using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DatasetStudio.Infrastructure.Configuration;

public sealed class ConnectionStringProvider : IConnectionStringProvider
{
    private const string ProtectorPurpose = "DatasetStudio.Config";

    private sealed class ConfigPayload
    {
        public string? EncryptedConnectionString { get; set; }
    }

    private readonly IAppPaths _paths;
    private readonly IDataProtector _protector;
    private readonly ILogger<ConnectionStringProvider> _logger;
    private readonly string? _configConnection;
    private readonly object _lock = new();
    private string? _savedConnection;

    public ConnectionStringProvider(
        IAppPaths paths,
        IConfiguration configuration,
        IDataProtectionProvider dataProtection,
        ILogger<ConnectionStringProvider> logger)
    {
        _paths = paths;
        _protector = dataProtection.CreateProtector(ProtectorPurpose);
        _logger = logger;

        var fromConfig = configuration["ConnectionStrings:DefaultConnection"];
        _configConnection = string.IsNullOrWhiteSpace(fromConfig) ? null : fromConfig.Trim();
        _savedConnection = LoadFromFile();
    }

    public string? Current
    {
        get
        {
            lock (_lock)
            {
                if (!string.IsNullOrWhiteSpace(_savedConnection))
                    return _savedConnection;
            }
            return _configConnection;
        }
    }

    public string Source
    {
        get
        {
            lock (_lock)
            {
                if (!string.IsNullOrWhiteSpace(_savedConnection))
                    return "ConfigFile";
            }
            return !string.IsNullOrWhiteSpace(_configConnection) ? "Configuration" : "None";
        }
    }

    public async Task SaveAsync(string connectionString, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var trimmed = connectionString.Trim();
        var encrypted = _protector.Protect(trimmed);
        var json = JsonSerializer.Serialize(new ConfigPayload { EncryptedConnectionString = encrypted }, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        var dir = Path.GetDirectoryName(_paths.ConfigFile);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tempPath = _paths.ConfigFile + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, ct);
        File.Move(tempPath, _paths.ConfigFile, overwrite: true);

        lock (_lock)
        {
            _savedConnection = trimmed;
        }
    }

    public async Task<(bool Ok, string? Error, bool DatabaseMissing)> TestAsync(string connectionString, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return (false, "Connection string is empty.", false);

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Timeout = 5,
                CommandTimeout = 5
            };

            await using var conn = new NpgsqlConnection(builder.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.CommandTimeout = 5;
            await cmd.ExecuteScalarAsync(ct);
            return (true, null, false);
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == "3D000")
        {
            return (false, pgEx.MessageText, true);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, false);
        }
    }

    private string? LoadFromFile()
    {
        if (!File.Exists(_paths.ConfigFile))
            return null;

        try
        {
            var json = File.ReadAllText(_paths.ConfigFile);
            var payload = JsonSerializer.Deserialize<ConfigPayload>(json);
            if (string.IsNullOrWhiteSpace(payload?.EncryptedConnectionString))
                return null;
            return _protector.Unprotect(payload.EncryptedConnectionString);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read or decrypt config file at {ConfigFile}", _paths.ConfigFile);
            return null;
        }
    }
}
