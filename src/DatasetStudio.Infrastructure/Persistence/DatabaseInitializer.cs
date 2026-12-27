using DatasetStudio.Application.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Persistence;

public sealed class DatabaseInitializer : IDatabaseState, IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConnectionStringProvider _connectionStringProvider;
    private readonly ILogger<DatabaseInitializer> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private volatile bool _isReady;
    private volatile string? _lastError;

    public DatabaseInitializer(
        IServiceScopeFactory scopeFactory,
        IConnectionStringProvider connectionStringProvider,
        ILogger<DatabaseInitializer> logger)
    {
        _scopeFactory = scopeFactory;
        _connectionStringProvider = connectionStringProvider;
        _logger = logger;
    }

    public bool IsReady => _isReady;
    public string? LastError => _lastError;

    public async Task WaitUntilReadyAsync(CancellationToken ct = default)
    {
        if (_isReady)
            return;
        await _readyTcs.Task.WaitAsync(ct);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeCoreAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _isReady = false;
            _logger.LogWarning(ex, "Database initialization deferred; setup screen will be available.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> ReinitializeAsync(CancellationToken ct = default) => InitializeCoreAsync(ct);

    private async Task<bool> InitializeCoreAsync(CancellationToken ct)
    {
        await _initLock.WaitAsync(ct);
        try
        {
            var connStr = _connectionStringProvider.Current;
            if (string.IsNullOrWhiteSpace(connStr))
            {
                _isReady = false;
                _lastError = "Database connection string is not configured.";
                _logger.LogInformation("No database connection string configured yet.");
                return false;
            }

            var (ok, error, dbMissing) = await _connectionStringProvider.TestAsync(connStr, ct);
            if (!ok && !dbMissing)
            {
                _isReady = false;
                _lastError = error ?? "Unable to connect to PostgreSQL.";
                _logger.LogWarning("Database connection test failed: {Error}", _lastError);
                return false;
            }

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync(ct);

            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            foreach (var roleName in new[] { "Admin", "User" })
            {
                if (!await roleManager.RoleExistsAsync(roleName))
                {
                    var result = await roleManager.CreateAsync(new IdentityRole<Guid>(roleName));
                    if (!result.Succeeded)
                    {
                        _logger.LogWarning("Failed creating role {Role}: {Errors}",
                            roleName, string.Join(", ", result.Errors.Select(e => e.Description)));
                    }
                }
            }

            _lastError = null;
            _isReady = true;
            _readyTcs.TrySetResult();
            _logger.LogInformation("Database initialized and ready.");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _isReady = false;
            _lastError = ex.Message;
            _logger.LogError(ex, "Database initialization failed.");
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }
}
