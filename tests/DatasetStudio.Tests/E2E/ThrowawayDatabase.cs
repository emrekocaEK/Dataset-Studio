using Npgsql;

namespace DatasetStudio.Tests.E2E;

public sealed class ThrowawayDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;
    public string DatabaseName { get; }
    public string ConnectionString { get; }
    public string Host { get; }
    public int Port { get; }
    public string Username { get; }
    public string? Password { get; }

    private ThrowawayDatabase(
        string adminConnectionString,
        string databaseName,
        string connectionString,
        string host,
        int port,
        string username,
        string? password)
    {
        _adminConnectionString = adminConnectionString;
        DatabaseName = databaseName;
        ConnectionString = connectionString;
        Host = host;
        Port = port;
        Username = username;
        Password = password;
    }

    public static async Task<ThrowawayDatabase> CreateAsync(CancellationToken ct = default)
    {
        var baseCs = Environment.GetEnvironmentVariable("DATASETSTUDIO_TEST_CONNECTION");
        Skip.If(string.IsNullOrWhiteSpace(baseCs),
            "DATASETSTUDIO_TEST_CONNECTION environment variable is not set; skipping PostgreSQL E2E test.");

        var baseBuilder = new NpgsqlConnectionStringBuilder(baseCs);
        var adminBuilder = new NpgsqlConnectionStringBuilder(baseCs)
        {
            Database = string.IsNullOrWhiteSpace(baseBuilder.Database) ? "postgres" : baseBuilder.Database,
            Pooling = false
        };

        var dbName = $"datasetstudio_e2e_{Guid.NewGuid():N}"[..26];
        if (dbName.Equals("ClinicManagement", StringComparison.OrdinalIgnoreCase) ||
            dbName.Equals("DatasetStudio", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to use protected database name: {dbName}");
        }

        await using (var conn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""CREATE DATABASE "{dbName}" """;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var targetBuilder = new NpgsqlConnectionStringBuilder(baseCs)
        {
            Database = dbName,
            Pooling = true
        };

        return new ThrowawayDatabase(
            adminBuilder.ConnectionString,
            dbName,
            targetBuilder.ConnectionString,
            baseBuilder.Host ?? "localhost",
            baseBuilder.Port > 0 ? baseBuilder.Port : 5432,
            baseBuilder.Username ?? "postgres",
            baseBuilder.Password);
    }

    public async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        try
        {
            await using var conn = new NpgsqlConnection(_adminConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""DROP DATABASE IF EXISTS "{DatabaseName}" WITH (FORCE)""";
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: failed to drop throwaway DB {DatabaseName}: {ex.Message}");
        }
    }
}
