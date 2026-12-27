using System.Collections.Concurrent;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DatasetStudio.Infrastructure.Research;

public sealed class ResearchWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDatabaseState _databaseState;
    private readonly ResearchJobRunner _runner;
    private readonly IOptions<ResearchOptionsConfig> _config;
    private readonly ILogger<ResearchWorker> _logger;
    private readonly string _instanceId;

    public ResearchWorker(
        IServiceScopeFactory scopeFactory,
        IDatabaseState databaseState,
        ResearchJobRunner runner,
        IOptions<ResearchOptionsConfig> config,
        ILogger<ResearchWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _databaseState = databaseState;
        _runner = runner;
        _config = config;
        _logger = logger;

        var raw = $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        _instanceId = raw.Length > 32 ? raw[..32] : raw;
    }

    public string InstanceId => _instanceId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _databaseState.WaitUntilReadyAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await RecoverOnStartupAsync(stoppingToken);

        var activeTasks = new ConcurrentDictionary<Guid, Task>();
        var maxConcurrent = Math.Max(1, _config.Value.MaxConcurrentJobs);
        var leaseSeconds = Math.Max(6, _config.Value.LeaseSeconds);
        var pollDelay = TimeSpan.FromMilliseconds(Math.Max(200, _config.Value.PollIntervalMs));

        _logger.LogInformation("ResearchWorker started (InstanceId={InstanceId}, MaxConcurrent={MaxConcurrent}, Lease={Lease}s).",
            _instanceId, maxConcurrent, leaseSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Clean up completed tasks
                foreach (var (id, task) in activeTasks.ToArray())
                {
                    if (task.IsCompleted)
                        activeTasks.TryRemove(id, out _);
                }

                // Claim new jobs up to concurrency limit
                while (activeTasks.Count < maxConcurrent && !stoppingToken.IsCancellationRequested)
                {
                    Guid? nextJobId;
                    using (var scope = _scopeFactory.CreateScope())
                    {
                        var jobs = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
                        nextJobId = await jobs.TryClaimNextAsync(_instanceId, leaseSeconds, stoppingToken);
                    }

                    if (!nextJobId.HasValue)
                        break;

                    var jobId = nextJobId.Value;
                    var task = Task.Run(async () =>
                    {
                        try
                        {
                            await _runner.RunAsync(jobId, _instanceId, stoppingToken);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "ResearchWorker task crashed for job {JobId}.", jobId);
                        }
                    }, CancellationToken.None);

                    activeTasks[jobId] = task;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in ResearchWorker polling loop.");
            }

            try
            {
                await Task.Delay(pollDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (!activeTasks.IsEmpty)
        {
            try
            {
                await Task.WhenAll(activeTasks.Values).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // Lease expiry will recover any remaining jobs.
            }
        }
    }

    private async Task RecoverOnStartupAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var sources = scope.ServiceProvider.GetRequiredService<ISourceRepository>();
            var jobs = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
            var settings = scope.ServiceProvider.GetService<ISettingsStore>();

            var resume = _config.Value.ResumeInterruptedJobs;
            if (settings is not null)
            {
                var settingVal = await settings.GetAsync(SettingsService.KeyResumeInterruptedJobs, null, ct);
                if (bool.TryParse(settingVal, out var parsed))
                    resume = parsed;
            }

            var resetSources = await sources.ResetStaleFetchingAsync(null, ct);
            var recoveredJobs = await jobs.RecoverOrphanedJobsAsync(resume, ct);

            if (resetSources > 0 || recoveredJobs > 0)
            {
                _logger.LogInformation(
                    "Startup recovery complete: reset {Sources} stale source(s), recovered {Jobs} orphaned job(s) (resume={Resume}).",
                    resetSources, recoveredJobs, resume);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Startup recovery failed; will retry via lease expiry.");
        }
    }
}
