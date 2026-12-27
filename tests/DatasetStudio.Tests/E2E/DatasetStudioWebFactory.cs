using DatasetStudio.Application.Abstractions;
using DatasetStudio.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Tests.E2E;

public sealed class DatasetStudioWebFactory : WebApplicationFactory<Program>
{
    private readonly string? _connectionString;
    private readonly bool _ownsDataDir;
    private readonly string? _prevAspNetCoreEnv;
    private readonly string? _prevDataDir;
    private readonly Dictionary<string, string?> _extraConfig;

    public string DataDir { get; }

    public DatasetStudioWebFactory(
        string? connectionString,
        string? sharedDataDir = null,
        Dictionary<string, string?>? extraConfig = null)
    {
        _connectionString = connectionString;
        _extraConfig = extraConfig ?? new Dictionary<string, string?>();

        _prevAspNetCoreEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        _prevDataDir = Environment.GetEnvironmentVariable("DATASETSTUDIO_DATA_DIR");

        if (!string.IsNullOrWhiteSpace(sharedDataDir))
        {
            DataDir = sharedDataDir;
            _ownsDataDir = false;
        }
        else
        {
            DataDir = Path.Combine(Path.GetTempPath(), $"datasetstudio_e2e_{Guid.NewGuid():N}");
            _ownsDataDir = true;
        }

        Directory.CreateDirectory(DataDir);

        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Testing");
        Environment.SetEnvironmentVariable("DATASETSTUDIO_DATA_DIR", DataDir);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        var overrides = new Dictionary<string, string?>
        {
            ["App:LaunchBrowser"] = "false",
            ["Research:LeaseSeconds"] = "3",
            ["Research:PollIntervalMs"] = "200",
            ["Research:RequestDelayMs"] = "0",
            ["Research:MaxConcurrentJobs"] = "2"
        };

        if (_connectionString is not null)
        {
            overrides["ConnectionStrings:DefaultConnection"] = _connectionString;
        }

        foreach (var kv in _extraConfig)
        {
            overrides[kv.Key] = kv.Value;
        }

        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(overrides);
        });
    }

    public async Task WaitForDatabaseReadyAsync(TimeSpan? timeout = null)
    {
        var dbState = Services.GetRequiredService<IDatabaseState>();
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        await dbState.WaitUntilReadyAsync(cts.Token);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();

        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", _prevAspNetCoreEnv);
        Environment.SetEnvironmentVariable("DATASETSTUDIO_DATA_DIR", _prevDataDir);

        if (_ownsDataDir && Directory.Exists(DataDir))
        {
            for (var i = 0; i < 5; i++)
            {
                try
                {
                    Directory.Delete(DataDir, recursive: true);
                    break;
                }
                catch (IOException)
                {
                    await Task.Delay(150);
                }
                catch (UnauthorizedAccessException)
                {
                    await Task.Delay(150);
                }
            }
        }
    }
}
