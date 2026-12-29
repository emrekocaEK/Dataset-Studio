using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Connectors;
using DatasetStudio.Infrastructure.Parsing;
using DatasetStudio.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DatasetStudio.Infrastructure.Research;

public sealed class ResearchJobRunner
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IResearchProgressNotifier _notifier;
    private readonly IOptions<ResearchOptionsConfig> _config;
    private readonly IClock _clock;
    private readonly ILogger<ResearchJobRunner> _logger;

    public ResearchJobRunner(
        IServiceScopeFactory scopeFactory,
        IResearchProgressNotifier notifier,
        IOptions<ResearchOptionsConfig> config,
        IClock clock,
        ILogger<ResearchJobRunner> logger)
    {
        _scopeFactory = scopeFactory;
        _notifier = notifier;
        _config = config;
        _clock = clock;
        _logger = logger;
    }

    public async Task RunAsync(Guid jobId, string instanceId, CancellationToken hostCt)
    {
        var leaseSeconds = Math.Max(6, _config.Value.LeaseSeconds);
        var heartbeatInterval = TimeSpan.FromSeconds(Math.Max(1, leaseSeconds / 3));

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        var throttle = new ProgressThrottle();
        var domainLastRequest = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var domainLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        Guid ownerId = Guid.Empty;
        Guid projectId = Guid.Empty;
        Guid schemaId = Guid.Empty;
        JobKind jobKind = JobKind.Research;
        string? topic = null;
        bool isSeeded = false;
        var options = new ResearchOptions();
        var columnsHolder = new ColumnsHolder();
        using var schemaLock = new SemaphoreSlim(1, 1);

        try
        {
            using (var initScope = _scopeFactory.CreateScope())
            {
                var jobs = initScope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
                var projects = initScope.ServiceProvider.GetRequiredService<IProjectRepository>();
                var schemas = initScope.ServiceProvider.GetRequiredService<ISchemaRepository>();

                var job = await jobs.GetByIdAsync(jobId, jobCts.Token);
                if (job is null)
                {
                    _logger.LogWarning("Claimed job {JobId} no longer exists.", jobId);
                    return;
                }

                var project = job.Project ?? await projects.GetByIdAsync(job.ProjectId, jobCts.Token);
                var schema = (job.SchemaId.HasValue ? await schemas.GetByIdAsync(job.SchemaId.Value, jobCts.Token) : null)
                             ?? await schemas.GetLatestAsync(job.ProjectId, jobCts.Token);

                ownerId = job.CreatedById;
                projectId = job.ProjectId;
                schemaId = job.SchemaId ?? Guid.Empty;
                jobKind = job.Kind;
                topic = job.Topic;
                isSeeded = job.IsSeeded;
                options = job.GetOptions();
                columnsHolder.Current = schema?.GetColumns() ?? [];

                await _notifier.StatusAsync(new JobStatusDto(jobId, projectId, ResearchJobStatus.Running, null, null, _clock.UtcNow), CancellationToken.None);
                if (project is not null)
                    await _notifier.DashboardChangedAsync(project.OwnerId, CancellationToken.None);
            }

            // Start heartbeat loop
            var requestedAction = RequestedAction.None;
            var leaseLost = false;
            var heartbeatTask = RunHeartbeatAsync(jobId, instanceId, leaseSeconds, heartbeatInterval, jobCts,
                action => requestedAction = action,
                () => leaseLost = true);

            try
            {
                // Step 1: Seed sources once
                if (!isSeeded && jobKind is JobKind.Research or JobKind.DatasetDownload or JobKind.WebCollection)
                {
                    await SeedSourcesAsync(jobId, projectId, ownerId, topic, options, columnsHolder.Current, jobCts.Token);
                    await EmitProgressAsync(jobId, throttle, force: true);
                }

                // Step 2: Process sources in parallel
                var parallelism = Math.Clamp(options.Parallelism, 1, 16);
                var workers = new Task[parallelism];
                var stopReason = (string?)null;
                string? lastError = null;
                var finalStatus = ResearchJobStatus.Completed;
                var stopFlag = new StopState();

                for (var w = 0; w < parallelism; w++)
                {
                    workers[w] = ProcessLoopAsync(
                        jobId,
                        projectId,
                        ownerId,
                        instanceId,
                        jobKind,
                        topic,
                        options,
                        columnsHolder,
                        schemaLock,
                        domainLastRequest,
                        domainLocks,
                        () => requestedAction,
                        () => leaseLost,
                        stopFlag,
                        () => EmitProgressAsync(jobId, throttle, force: false),
                        jobCts.Token);
                }

                await Task.WhenAll(workers);

                if (leaseLost)
                {
                    _logger.LogWarning("Lost lease for job {JobId}; stopping local runner.", jobId);
                    return;
                }

                if (stopFlag.Status.HasValue)
                {
                    finalStatus = stopFlag.Status.Value;
                    stopReason = stopFlag.Reason;
                }
                else if (hostCt.IsCancellationRequested)
                {
                    // Host shutting down: leave lease/status alone so recovery picks it up cleanly.
                    return;
                }

                // Zero-record failure rule: a research job that discovered 0 sources or extracted 0 records is FAILED, never Completed.
                if (stopReason is "DatasetLimitReached" or "DurationLimit")
                {
                    using var skipScope = _scopeFactory.CreateScope();
                    var skipDb = skipScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var skipReason = stopReason == "DatasetLimitReached"
                        ? "Hedef veri seti sayısına ulaşıldı."
                        : "Araştırma süre limitine ulaşıldı.";
                    await skipDb.Sources
                        .Where(s => s.JobId == jobId && s.Status == SourceStatus.Pending)
                        .ExecuteUpdateAsync(u => u
                            .SetProperty(x => x.Status, SourceStatus.Skipped)
                            .SetProperty(x => x.LastError, skipReason)
                            .SetProperty(x => x.LockedBy, (string?)null)
                            .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null), CancellationToken.None);
                }

                if (finalStatus == ResearchJobStatus.Completed)
                {
                    using var verifyScope = _scopeFactory.CreateScope();
                    var verifyJobs = verifyScope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
                    var finalJob = await verifyJobs.GetByIdAsync(jobId, CancellationToken.None);
                    if (finalJob is not null)
                    {
                        if (finalJob.DiscoveredCount == 0)
                        {
                            finalStatus = ResearchJobStatus.Failed;
                            stopReason = "NoSourcesFound";
                            lastError = "Hiçbir veri kaynağı bulunamadı. Konuyu daha spesifik yazın veya doğrudan veri seti URL'si (CSV/Parquet/JSON) ekleyin.";
                        }
                        else if (finalJob.RecordCount == 0)
                        {
                            finalStatus = ResearchJobStatus.Failed;
                            stopReason = "NoRecordsExtracted";
                            lastError = "Taranan kaynaklardan hiçbir yapılandırılmış veri kaydı çıkarılamadı (0 kayıt). Kaynak giriş duvarı/JS gerektiriyor veya veri tablosu içermiyor olabilir.";
                        }
                    }
                }

                await FinalizeJobAsync(jobId, projectId, ownerId, instanceId, finalStatus, stopReason, lastError);
                await EmitProgressAsync(jobId, throttle, force: true);
            }
            finally
            {
                await jobCts.CancelAsync();
                try { await heartbeatTask; } catch (OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
        {
            _logger.LogInformation("Research job {JobId} interrupted by host shutdown.", jobId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error executing research job {JobId}.", jobId);
            await FinalizeJobAsync(jobId, projectId, ownerId, instanceId, ResearchJobStatus.Failed, "Error", ex.Message);
        }
        finally
        {
            foreach (var sem in domainLocks.Values)
                sem.Dispose();
        }
    }

    private async Task RunHeartbeatAsync(
        Guid jobId,
        string instanceId,
        int leaseSeconds,
        TimeSpan interval,
        CancellationTokenSource jobCts,
        Action<RequestedAction> onAction,
        Action onLeaseLost)
    {
        var lastTick = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(jobCts.Token))
        {
            try
            {
                var elapsedDelta = (long)Math.Round(lastTick.Elapsed.TotalSeconds);
                lastTick.Restart();

                using var scope = _scopeFactory.CreateScope();
                var jobs = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();

                var renewed = await jobs.RenewLeaseAsync(jobId, instanceId, leaseSeconds, elapsedDelta, jobCts.Token);
                if (!renewed)
                {
                    onLeaseLost();
                    await jobCts.CancelAsync();
                    return;
                }

                var action = await jobs.GetRequestedActionAsync(jobId, jobCts.Token);
                onAction(action);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Heartbeat error for job {JobId}.", jobId);
            }
        }
    }

    private async Task SeedSourcesAsync(
        Guid jobId,
        Guid projectId,
        Guid ownerId,
        string? topic,
        ResearchOptions options,
        IReadOnlyList<ColumnDefinition> columns,
        CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<ISourceRepository>();
        var jobs = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
        var normalizer = scope.ServiceProvider.GetRequiredService<IUrlNormalizer>();
        var discovery = scope.ServiceProvider.GetService<ISourceDiscoveryService>();

        var addedCount = 0;

        // Seed explicit user URLs (with smart upgrade for GitHub blob / Hugging Face dataset links)
        var hfProvider = scope.ServiceProvider.GetService<Search.HuggingFaceDatasetProvider>();
        foreach (var rawUrl in options.Urls ?? [])
        {
            if (addedCount >= options.MaxSources)
                break;

            if (string.IsNullOrWhiteSpace(rawUrl))
                continue;

            var candidateUrl = await UpgradeDatasetUrlAsync(rawUrl.Trim(), hfProvider, ct);

            if (!normalizer.TryNormalize(candidateUrl, out var normalized, out var domain))
            {
                await AddEventAsync(jobId, EventLevel.Warning, $"Skipping invalid URL: {rawUrl}", rawUrl, ct);
                continue;
            }

            if (!string.Equals(candidateUrl, rawUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                await AddEventAsync(jobId, EventLevel.Info, $"Akıllı URL dönüştürüldü: {candidateUrl}", candidateUrl, ct);
            }

            var src = new Source
            {
                ProjectId = projectId,
                JobId = jobId,
                Url = candidateUrl,
                NormalizedUrl = normalized,
                Domain = domain,
                DiscoveryMethod = options.DatasetCandidateId.HasValue ? DiscoveryMethod.HuggingFace : DiscoveryMethod.UserInput,
                Depth = 0,
                Status = SourceStatus.Pending,
                ProcessingStage = SourceProcessingStage.Discovered,
                CollectionMode = options.DatasetCandidateId.HasValue ? CollectionMode.ReadyDatasets : options.CollectionMode,
                DownloadMode = options.DownloadMode,
                DatasetCandidateId = options.DatasetCandidateId,
                SplitHint = LookupSplitHint(options.FileSplitMap, rawUrl.Trim(), candidateUrl, normalized),
                CreatedAt = _clock.UtcNow
            };

            if (options.DatasetCandidateId.HasValue)
            {
                var candRepo = scope.ServiceProvider.GetService<IDatasetCandidateRepository>();
                var cand = candRepo is not null ? await candRepo.GetByIdAsync(options.DatasetCandidateId.Value, ct) : null;
                if (cand is not null)
                {
                    src.DiscoveryMethod = cand.Platform;
                    src.License = cand.License;
                    src.ExpectedRowCount = cand.EstimatedRowCount;
                    var fMeta = cand.GetFiles().FirstOrDefault(f =>
                        string.Equals(f.DownloadUrl, rawUrl.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(f.DownloadUrl, candidateUrl, StringComparison.OrdinalIgnoreCase));
                    if (fMeta is not null)
                    {
                        src.ExpectedSizeBytes = fMeta.SizeBytes;
                        src.ExpectedRowCount = fMeta.EstimatedRows ?? cand.EstimatedRowCount;
                        src.SplitHint = fMeta.Split ?? src.SplitHint;
                        src.OriginalFileName = Path.GetFileName(fMeta.Path);
                        src.DocumentKind = fMeta.Format;
                    }
                }
            }

            if (await sources.AddIfNewAsync(src, ct))
            {
                addedCount++;
                await AddEventAsync(jobId, EventLevel.Info, $"[Kaynak bulundu] {candidateUrl}", candidateUrl, ct);
            }
        }

        // Auto-discover via search providers
        if (options.AutoDiscover && !string.IsNullOrWhiteSpace(topic))
        {
            if (discovery is null)
            {
                await AddEventAsync(jobId, EventLevel.Warning, "No search provider is configured; skipping auto-discovery.", null, ct);
            }
            else
            {
                var maxDiscover = options.TargetDatasetCount > 0 && addedCount == 0
                    ? Math.Clamp(options.TargetDatasetCount * 3, 6, Math.Max(10, Math.Min(50, options.MaxSources)))
                    : Math.Max(1, Math.Min(30, options.MaxSources - addedCount));
                var result = await discovery.DiscoverAsync(topic, columns, maxDiscover, new SearchContext(ownerId, projectId, jobId), ct);

                foreach (var warning in result.Warnings)
                {
                    await AddEventAsync(jobId, EventLevel.Warning, warning, null, ct);
                }

                if (result.ProvidersUsed.Count == 0 && result.Hits.Count == 0 && result.Warnings.Count == 0)
                {
                    await AddEventAsync(jobId, EventLevel.Warning, "No search provider configured; continuing with user-provided URLs.", null, ct);
                }

                foreach (var hit in result.Hits)
                {
                    if (addedCount >= Math.Max(options.MaxSources, options.TargetDatasetCount * 3))
                        break;

                    if (!normalizer.TryNormalize(hit.Url, out var normalized, out var domain))
                        continue;

                    var method = hit.Method ?? hit.Provider switch
                    {
                        ProviderKind.Tavily => DiscoveryMethod.Tavily,
                        ProviderKind.Firecrawl => DiscoveryMethod.Firecrawl,
                        _ => DiscoveryMethod.GeminiSearch
                    };

                    var isPlatformCatalog = method is DiscoveryMethod.HuggingFace or DiscoveryMethod.GitHub or DiscoveryMethod.Kaggle or DiscoveryMethod.Uci or DiscoveryMethod.Zenodo;
                    if (isPlatformCatalog && !options.IncludeDatasetPlatforms)
                        continue;
                    if (!isPlatformCatalog && !options.IncludeWebSearch)
                        continue;

                    var src = new Source
                    {
                        ProjectId = projectId,
                        JobId = jobId,
                        Url = hit.Url,
                        NormalizedUrl = normalized,
                        Domain = domain,
                        DiscoveryMethod = method,
                        Depth = 0,
                        Status = SourceStatus.Pending,
                        ProcessingStage = SourceProcessingStage.Discovered,
                        CollectionMode = isPlatformCatalog
                            ? CollectionMode.ReadyDatasets
                            : CollectionMode.WebCollection,
                        DownloadMode = DatasetDownloadMode.FullDataset,
                        Title = Truncate(hit.Title, 500),
                        CreatedAt = _clock.UtcNow
                    };

                    if (await sources.AddIfNewAsync(src, ct))
                        addedCount++;
                }

                if (result.Hits.Count > 0)
                {
                    await AddEventAsync(jobId, EventLevel.Info, $"Discovered {result.Hits.Count} candidate source(s) via {string.Join(", ", result.ProvidersUsed)}.", null, ct);
                }
            }
        }

        if (addedCount > 0)
        {
            await jobs.IncrementCountersAsync(jobId, new JobCounterDelta(Discovered: addedCount), ct);
        }

        await jobs.MarkSeededAsync(jobId, ct);
    }

    private async Task ProcessLoopAsync(
        Guid jobId,
        Guid projectId,
        Guid ownerId,
        string instanceId,
        JobKind jobKind,
        string? topic,
        ResearchOptions options,
        ColumnsHolder columnsHolder,
        SemaphoreSlim schemaLock,
        ConcurrentDictionary<string, DateTimeOffset> domainLastRequest,
        ConcurrentDictionary<string, SemaphoreSlim> domainLocks,
        Func<RequestedAction> getAction,
        Func<bool> isLeaseLost,
        StopState stopFlag,
        Func<Task> onProgress,
        CancellationToken ct)
    {
        var maxAttempts = Math.Max(1, options.MaxRetries);
        var lockSeconds = Math.Max(30, _config.Value.SourceLockSeconds);

        while (!ct.IsCancellationRequested && !isLeaseLost() && !stopFlag.Status.HasValue)
        {
            // Check control action from DB/heartbeat
            var action = getAction();
            if (action == RequestedAction.Pause)
            {
                stopFlag.TrySet(ResearchJobStatus.Paused, "UserPaused");
                return;
            }
            if (action == RequestedAction.Stop)
            {
                stopFlag.TrySet(ResearchJobStatus.Stopped, "UserStopped");
                return;
            }

            // Check duration limit and live requested action
            using (var checkScope = _scopeFactory.CreateScope())
            {
                var jobs = checkScope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
                var job = await jobs.GetByIdAsync(jobId, ct);
                if (job is null)
                    return;

                if (job.RequestedAction == RequestedAction.Pause)
                {
                    stopFlag.TrySet(ResearchJobStatus.Paused, "UserPaused");
                    return;
                }
                if (job.RequestedAction == RequestedAction.Stop)
                {
                    stopFlag.TrySet(ResearchJobStatus.Stopped, "UserStopped");
                    return;
                }
                if (options.TargetDatasetCount > 0 && job.SucceededCount >= options.TargetDatasetCount)
                {
                    stopFlag.TrySet(ResearchJobStatus.Completed, "DatasetLimitReached");
                    return;
                }
                var wallElapsed = job.StartedAt.HasValue ? (_clock.UtcNow - job.StartedAt.Value).TotalSeconds : 0.0;
                if (options.DurationMinutes is > 0 &&
                    (job.ElapsedSeconds >= options.DurationMinutes.Value * 60L || wallElapsed >= options.DurationMinutes.Value * 60.0))
                {
                    stopFlag.TrySet(ResearchJobStatus.Completed, "DurationLimit");
                    return;
                }
            }

            Source? source;
            using (var claimScope = _scopeFactory.CreateScope())
            {
                var sourceRepo = claimScope.ServiceProvider.GetRequiredService<ISourceRepository>();
                source = await sourceRepo.ClaimNextPendingAsync(jobId, instanceId, lockSeconds, maxAttempts, ct);
                if (source is null)
                {
                    var pending = await sourceRepo.CountAsync(jobId: jobId, status: SourceStatus.Pending, ct: ct);
                    var fetching = await sourceRepo.CountAsync(jobId: jobId, status: SourceStatus.Fetching, ct: ct);
                    if (pending == 0 && fetching == 0)
                        return;
                }
            }

            if (source is null)
            {
                await Task.Delay(250, ct);
                continue;
            }

            await ProcessSingleSourceAsync(
                source,
                jobId,
                projectId,
                ownerId,
                jobKind,
                topic,
                options,
                columnsHolder,
                schemaLock,
                maxAttempts,
                domainLastRequest,
                domainLocks,
                ct);

            await onProgress();
        }
    }

    private async Task ProcessSingleSourceAsync(
        Source source,
        Guid jobId,
        Guid projectId,
        Guid ownerId,
        JobKind jobKind,
        string? topic,
        ResearchOptions options,
        ColumnsHolder columnsHolder,
        SemaphoreSlim schemaLock,
        int maxAttempts,
        ConcurrentDictionary<string, DateTimeOffset> domainLastRequest,
        ConcurrentDictionary<string, SemaphoreSlim> domainLocks,
        CancellationToken ct)
    {
        var effectiveDelayMs = _config.Value.RequestDelayMs ?? options.RequestDelayMs;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sourceRepo = scope.ServiceProvider.GetRequiredService<ISourceRepository>();
        var jobRepo = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
        var rawRepo = scope.ServiceProvider.GetRequiredService<IRawRecordRepository>();
        var recordRepo = scope.ServiceProvider.GetRequiredService<IDatasetRecordRepository>();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        var detector = scope.ServiceProvider.GetRequiredService<IDocumentTypeDetector>();
        var parsers = scope.ServiceProvider.GetServices<IDocumentParser>().ToList();
        var extractor = scope.ServiceProvider.GetRequiredService<IRecordExtractor>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        // Reload tracked entity in this scope
        var tracked = await sourceRepo.GetByIdAsync(source.Id, ct);
        if (tracked is null)
            return;

        try
        {
            byte[]? contentBytes = null;
            string? contentType = tracked.ContentType;
            SourceFetch fetch;
            Uri? baseUri = null;
            string? markdownContent = null;
            var storagePathForRead = (string?)null;
            var isLargeBinaryOnDisk = false;

            if (tracked.DiscoveryMethod == DiscoveryMethod.Upload || tracked.Url.StartsWith("upload://", StringComparison.OrdinalIgnoreCase))
            {
                tracked.ProcessingStage = SourceProcessingStage.DownloadCompleted;
                sourceRepo.Update(tracked);
                await uow.SaveChangesAsync(ct);

                var latestFetch = await sourceRepo.GetLatestFetchAsync(tracked.Id, ct);
                if (latestFetch is null || string.IsNullOrWhiteSpace(latestFetch.StoragePath) || !storage.Exists(latestFetch.StoragePath))
                {
                    throw new InvalidOperationException("Yüklenen dosya depolama alanında bulunamadı.");
                }

                storagePathForRead = latestFetch.StoragePath;
                contentType = latestFetch.ContentType ?? tracked.ContentType;
                fetch = latestFetch;
                isLargeBinaryOnDisk = true;
            }
            else
            {
                // Hard Preview Guard: NEVER allow a 100-row preview endpoint to be downloaded as a full dataset!
                if (JsonParser.IsHuggingFacePreviewEndpoint(tracked.Url))
                {
                    var hfProvider = scope.ServiceProvider.GetService<Search.HuggingFaceDatasetProvider>();
                    var upgraded = await UpgradeDatasetUrlAsync(tracked.Url, hfProvider, ct);
                    if (JsonParser.IsHuggingFacePreviewEndpoint(upgraded))
                    {
                        await HandleFetchFailureAsync(
                            tracked, sourceRepo, jobRepo, uow,
                            "100 kayıtlık önizleme bağlantısı tam veri seti olarak indirilemez.",
                            isTransient: false, maxAttempts, effectiveDelayMs, ct);
                        return;
                    }
                    tracked.Url = upgraded;
                }

                baseUri = new Uri(tracked.Url);

                // Robots.txt check (skip for official API/data catalog downloads)
                var isCatalogDownload = tracked.DiscoveryMethod is DiscoveryMethod.HuggingFace or DiscoveryMethod.GitHub or DiscoveryMethod.Kaggle or DiscoveryMethod.Uci or DiscoveryMethod.Zenodo
                                        || tracked.CollectionMode == CollectionMode.ReadyDatasets;
                if (options.RespectRobotsTxt && !isCatalogDownload)
                {
                    var robots = scope.ServiceProvider.GetRequiredService<IRobotsPolicy>();
                    var allowed = await robots.IsAllowedAsync(baseUri, "DatasetStudio", ct);
                    if (!allowed)
                    {
                        await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, "Disallowed by robots.txt", ct);
                        return;
                    }
                }

                // Per-domain politeness delay
                if (effectiveDelayMs > 0)
                {
                    var domainLock = domainLocks.GetOrAdd(tracked.Domain, _ => new SemaphoreSlim(1, 1));
                    await domainLock.WaitAsync(ct);
                    try
                    {
                        if (domainLastRequest.TryGetValue(tracked.Domain, out var last))
                        {
                            var elapsed = (_clock.UtcNow - last).TotalMilliseconds;
                            var wait = effectiveDelayMs - elapsed;
                            if (wait > 0)
                                await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
                        }
                        domainLastRequest[tracked.Domain] = _clock.UtcNow;
                    }
                    finally
                    {
                        domainLock.Release();
                    }
                }

                // Lookup optional checksum from candidate metadata for cache reuse & integrity verification
                string? expectedChecksum = null;
                if (tracked.DatasetCandidateId.HasValue)
                {
                    var candRepo = scope.ServiceProvider.GetService<IDatasetCandidateRepository>();
                    var cand = candRepo is not null ? await candRepo.GetByIdAsync(tracked.DatasetCandidateId.Value, ct) : null;
                    if (cand is not null)
                    {
                        var fMeta = cand.GetFiles().FirstOrDefault(f => string.Equals(f.DownloadUrl, tracked.Url, StringComparison.OrdinalIgnoreCase));
                        expectedChecksum = fMeta?.Checksum;
                    }
                }

                // Check cache reuse first (never redundantly re-download an identical verified file!)
                var cached = await sourceRepo.FindVerifiedCachedFetchAsync(projectId, tracked.NormalizedUrl, expectedChecksum, ct);
                if (cached is not null && !string.IsNullOrWhiteSpace(cached.StoragePath) && storage.Exists(cached.StoragePath))
                {
                    fetch = new SourceFetch
                    {
                        Id = Guid.NewGuid(),
                        SourceId = tracked.Id,
                        FetchedAt = _clock.UtcNow,
                        HttpStatus = 200,
                        ContentType = cached.ContentType,
                        ByteSize = cached.ByteSize,
                        BytesDownloaded = cached.ByteSize,
                        TotalBytes = cached.ByteSize,
                        Sha256 = cached.Sha256,
                        ETag = cached.ETag,
                        StoragePath = cached.StoragePath,
                        DurationMs = 0,
                        FetchMethod = FetchMethod.Http,
                        ReusedCachedFile = true,
                        CreatedAt = _clock.UtcNow
                    };
                    await sourceRepo.AddFetchAsync(fetch, ct);
                    tracked.ProcessingStage = SourceProcessingStage.DownloadCompleted;
                    sourceRepo.Update(tracked);
                    await uow.SaveChangesAsync(ct);

                    storagePathForRead = cached.StoragePath;
                    contentType = cached.ContentType;
                    isLargeBinaryOnDisk = true;
                    await AddEventAsync(jobId, EventLevel.Info,
                        $"[İndirme tamamlandı] Doğrulanmış yerel dosya yeniden kullanıldı ({cached.ByteSize:N0} byte): {tracked.Url}",
                        tracked.Url, ct);
                }
                else
                {
                    // Stage: DownloadStarted
                    tracked.ProcessingStage = SourceProcessingStage.DownloadStarted;
                    sourceRepo.Update(tracked);
                    await uow.SaveChangesAsync(ct);
                    await AddEventAsync(jobId, EventLevel.Info, $"[İndirme başladı] {tracked.Url}", tracked.Url, ct);

                    var isDirectFileOrDataset = isCatalogDownload || CrawlLinkFilter.IsDirectDataUrl(baseUri) ||
                                                tracked.DocumentKind is DocumentKind.Parquet or DocumentKind.Csv or DocumentKind.Jsonl or DocumentKind.Json or DocumentKind.Xlsx or DocumentKind.Zip;

                    if (isDirectFileOrDataset)
                    {
                        var downloader = scope.ServiceProvider.GetRequiredService<StreamingFileDownloader>();
                        string? kaggleCred = null;
                        if (baseUri.Host.EndsWith("kaggle.com", StringComparison.OrdinalIgnoreCase))
                        {
                            var credStore = scope.ServiceProvider.GetService<ICredentialStore>();
                            kaggleCred = credStore is not null ? await credStore.GetKeyAsync(ownerId, ProviderKind.Kaggle, ct) : null;
                        }

                        var fetchId = Guid.NewGuid();
                        var lastPctLogged = -1;
                        var dlTimeout = Math.Max(_config.Value.DownloadTimeoutSeconds, _config.Value.FetchTimeoutSeconds);
                        var dlResult = await downloader.DownloadToStorageAsync(
                            new StreamingDownloadRequest(
                                Uri: baseUri,
                                ProjectId: projectId,
                                FetchId: fetchId,
                                OriginalFileName: tracked.OriginalFileName,
                                ExpectedSizeBytes: tracked.ExpectedSizeBytes,
                                ExpectedChecksum: expectedChecksum,
                                MaxBytes: Math.Max(10L * 1024 * 1024, options.MaxDownloadBytes),
                                TimeoutSeconds: Math.Max(60, dlTimeout),
                                KaggleCredential: kaggleCred,
                                SourceId: tracked.Id,
                                ReadIdleTimeoutSeconds: Math.Max(15, _config.Value.DownloadReadIdleTimeoutSeconds),
                                MaxRetries: Math.Max(1, Math.Min(options.MaxRetries, _config.Value.DownloadMaxRetries)),
                                BaseRetryDelayMs: Math.Max(100, _config.Value.DownloadRetryBaseDelayMs)),
                            onProgress: async (downloaded, total) =>
                            {
                                if (total is > 0)
                                {
                                    var pct = (int)Math.Clamp(downloaded * 100.0 / total.Value, 0, 100);
                                    if (pct >= lastPctLogged + 25 || pct == 100)
                                    {
                                        lastPctLogged = pct;
                                        await AddEventAsync(jobId, EventLevel.Info,
                                            $"[İndirme] {downloaded / 1024.0 / 1024.0:0.00} MB / {total.Value / 1024.0 / 1024.0:0.00} MB (%{pct})",
                                            tracked.Url, ct);
                                    }
                                }
                                else if (downloaded >= (lastPctLogged + 1) * 5L * 1024 * 1024)
                                {
                                    lastPctLogged = (int)(downloaded / (5L * 1024 * 1024));
                                    await AddEventAsync(jobId, EventLevel.Info,
                                        $"[İndirme] {downloaded / 1024.0 / 1024.0:0.00} MB indirildi...",
                                        tracked.Url, ct);
                                }
                            },
                            ct: ct);

                        if (!dlResult.Success || string.IsNullOrWhiteSpace(dlResult.StoragePath))
                        {
                            await HandleFetchFailureAsync(
                                tracked, sourceRepo, jobRepo, uow,
                                dlResult.Error ?? "İndirme başarısız.",
                                dlResult.IsTransient, maxAttempts, effectiveDelayMs, ct);
                            return;
                        }

                        fetch = new SourceFetch
                        {
                            Id = fetchId,
                            SourceId = tracked.Id,
                            FetchedAt = _clock.UtcNow,
                            HttpStatus = dlResult.StatusCode,
                            ContentType = Truncate(dlResult.ContentType, 255),
                            ByteSize = dlResult.ByteSize,
                            BytesDownloaded = dlResult.BytesDownloaded,
                            TotalBytes = dlResult.TotalBytes,
                            Sha256 = dlResult.Sha256,
                            ETag = Truncate(dlResult.ETag, 255),
                            IsPartial = false,
                            ReusedCachedFile = false,
                            StoragePath = dlResult.StoragePath,
                            DurationMs = dlResult.DurationMs,
                            FetchMethod = FetchMethod.Http,
                            CreatedAt = _clock.UtcNow
                        };
                        await sourceRepo.AddFetchAsync(fetch, ct);
                        tracked.OriginalFileName ??= Truncate(dlResult.FileName, 500);
                        tracked.ProcessingStage = SourceProcessingStage.DownloadCompleted;
                        sourceRepo.Update(tracked);
                        await uow.SaveChangesAsync(ct);

                        storagePathForRead = dlResult.StoragePath;
                        contentType = dlResult.ContentType;
                        isLargeBinaryOnDisk = true;

                        if (!string.IsNullOrWhiteSpace(dlResult.FinalUrl) && Uri.TryCreate(dlResult.FinalUrl, UriKind.Absolute, out var finalUri))
                            baseUri = finalUri;

                        var resumedNote = dlResult.Resumed ? " (kaldığı yerden devam edildi)" : "";
                        await AddEventAsync(jobId, EventLevel.Info,
                            $"[İndirme tamamlandı] {dlResult.ByteSize:N0} byte • SHA256: {dlResult.Sha256?[..12]}...{resumedNote}",
                            tracked.Url, ct);
                    }
                    else
                    {
                        var fetcher = scope.ServiceProvider.GetRequiredService<IWebFetcher>();
                        var fetchResult = await fetcher.FetchAsync(baseUri, new FetchOptions(_config.Value.FetchTimeoutSeconds), ct);

                        if (!fetchResult.Success)
                        {
                            await HandleFetchFailureAsync(
                                tracked, sourceRepo, jobRepo, uow,
                                fetchResult.Error ?? "Fetch failed",
                                fetchResult.IsTransient,
                                maxAttempts,
                                effectiveDelayMs,
                                ct);
                            return;
                        }

                        contentBytes = fetchResult.Content;
                        contentType = fetchResult.ContentType;
                        var fetchMethod = FetchMethod.Http;

                        // Optional Firecrawl fallback for thin/JS HTML pages
                        if (options.UseFirecrawl && IsLikelyHtml(tracked.Url, contentType, contentBytes))
                        {
                            var visibleLength = EstimateVisibleTextLength(contentBytes);
                            if (visibleLength < 200)
                            {
                                var scraper = scope.ServiceProvider.GetService<IScrapeProvider>();
                                if (scraper is not null)
                                {
                                    var scraped = await scraper.ScrapeAsync(tracked.Url, ownerId, projectId, jobId, ct);
                                    if (scraped.Success && !string.IsNullOrWhiteSpace(scraped.Html))
                                    {
                                        contentBytes = Encoding.UTF8.GetBytes(scraped.Html);
                                        contentType = "text/html; charset=utf-8";
                                        markdownContent = scraped.Markdown;
                                        fetchMethod = FetchMethod.Firecrawl;
                                    }
                                }
                            }
                        }

                        var fetchId = Guid.NewGuid();
                        var sha = Convert.ToHexStringLower(SHA256.HashData(contentBytes));
                        using var saveStream = new MemoryStream(contentBytes);
                        var storagePath = await storage.SaveAsync(StorageCategories.Raw, $"{projectId:N}/{fetchId:N}.bin", saveStream, ct);

                        fetch = new SourceFetch
                        {
                            Id = fetchId,
                            SourceId = tracked.Id,
                            FetchedAt = _clock.UtcNow,
                            HttpStatus = fetchResult.StatusCode,
                            ContentType = Truncate(contentType, 255),
                            ByteSize = contentBytes.LongLength,
                            BytesDownloaded = contentBytes.LongLength,
                            TotalBytes = contentBytes.LongLength,
                            Sha256 = sha,
                            StoragePath = storagePath,
                            DurationMs = fetchResult.DurationMs,
                            FetchMethod = fetchMethod,
                            CreatedAt = _clock.UtcNow
                        };
                        await sourceRepo.AddFetchAsync(fetch, ct);
                        tracked.ProcessingStage = SourceProcessingStage.DownloadCompleted;
                        sourceRepo.Update(tracked);
                        await uow.SaveChangesAsync(ct);

                        storagePathForRead = storagePath;
                        if (!string.IsNullOrWhiteSpace(fetchResult.FinalUrl) && Uri.TryCreate(fetchResult.FinalUrl, UriKind.Absolute, out var finalUri))
                            baseUri = finalUri;
                    }
                }
            }

            // Detect document format using header slice from disk (no full RAM copy for big files!)
            var headerBuf = new byte[4096];
            int headerLen;
            if (contentBytes is not null)
            {
                headerLen = Math.Min(contentBytes.Length, 4096);
                Array.Copy(contentBytes, headerBuf, headerLen);
            }
            else
            {
                await using var hs = storage.OpenRead(storagePathForRead!);
                headerLen = await hs.ReadAsync(headerBuf.AsMemory(0, 4096), ct);
            }

            var docKind = detector.Detect(
                tracked.OriginalFileName ?? tracked.Url,
                contentType,
                headerBuf.AsSpan(0, headerLen));

            tracked.ContentType = Truncate(contentType, 255);
            tracked.DocumentKind = docKind;

            var isAllowedFormat = tracked.DiscoveryMethod == DiscoveryMethod.Upload
                                  || options.AllowedFormats.Contains(docKind)
                                  || (docKind == DocumentKind.Text && options.AllowedFormats.Contains(DocumentKind.Html))
                                  || docKind == DocumentKind.Zip;

            if (!isAllowedFormat)
            {
                await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, $"Format {docKind} not in allowed formats.", ct);
                return;
            }

            // Stage: Parsing
            tracked.ProcessingStage = SourceProcessingStage.Parsing;
            sourceRepo.Update(tracked);
            await uow.SaveChangesAsync(ct);
            await AddEventAsync(jobId, EventLevel.Info, $"[Veri ayrıştırılıyor] {docKind}", tracked.Url, ct);

            var extractedAll = new List<(ExtractedRecord Record, DataSplit SplitHint)>();
            var sourceDiscoveredColumns = new List<ColumnDefinition>();
            var sourceColumnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectSourceCols(IReadOnlyList<ExtractedRecord> batch)
            {
                foreach (var c in batch.Where(e => e.DiscoveredColumns is { Count: > 0 }).SelectMany(e => e.DiscoveredColumns!))
                {
                    if (sourceDiscoveredColumns.Count < 100 && sourceColumnNames.Add(c.Name))
                        sourceDiscoveredColumns.Add(c);
                }
            }
            // In AutoSchema mode, extract each structured dataset's own native schema without forcing previous datasets' columns;
            // for HTML/PDF/Text pages keep existing project columns when available so structured card/JSON-LD extraction works!
            var isTabularDatasetKind = docKind is DocumentKind.Csv or DocumentKind.Json or DocumentKind.Jsonl or DocumentKind.Parquet or DocumentKind.Xlsx or DocumentKind.Zip;
            IReadOnlyList<ColumnDefinition> targetColsForExtract = (options.AutoSchema && isTabularDatasetKind) || columnsHolder.Current.Count == 0
                ? []
                : columnsHolder.Current;
            var defaultSplit = ParseSplitHint(tracked.SplitHint);
            long? verifiedSourceRowCount = null;
            var allLinks = new List<string>();
            var parsedTitle = (string?)null;
            var parsedTextLength = 0;
            var parsedTableCount = 0;
            var combinedTextForFilter = string.Empty;

            if (docKind == DocumentKind.Zip)
            {
                var unpacker = scope.ServiceProvider.GetRequiredService<ZipDatasetUnpacker>();
                await using var zStream = storage.OpenRead(storagePathForRead!);
                var entries = await unpacker.UnpackAndParseAsync(zStream, options.MaxDownloadBytes, maxRowsPerEntry: null, ct);

                foreach (var entry in entries)
                {
                    var ctx = new ExtractionContext(ownerId, projectId, jobId, $"{tracked.Url}#{entry.EntryPath}", topic, options, null);
                    var entryExtracted = await extractor.ExtractAsync(entry.Document, targetColsForExtract, ctx, ct);
                    var entrySplit = ParseSplitHint(entry.SplitHint) ?? defaultSplit;

                    if (entryExtracted.Count > 0 && (options.AutoSchema || columnsHolder.Current.Count == 0))
                    {
                        CollectSourceCols(entryExtracted);
                        var disc = entryExtracted.Where(e => e.DiscoveredColumns is { Count: > 0 })
                            .SelectMany(e => e.DiscoveredColumns!)
                            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                        if (disc.Count > 0)
                            await MergeDiscoveredColumnsAsync(projectId, jobId, disc, columnsHolder, schemaLock, ct);
                    }

                    foreach (var er in entryExtracted)
                        extractedAll.Add((er, entrySplit ?? DataSplit.None));
                }
                parsedTableCount = entries.Sum(e => e.Document.Tables.Count);
            }
            else if (docKind == DocumentKind.Parquet && isLargeBinaryOnDisk)
            {
                var pqParser = parsers.OfType<ParquetParser>().FirstOrDefault() ?? new ParquetParser();
                await using var pqStream = storage.OpenRead(storagePathForRead!);
                verifiedSourceRowCount = await ParquetParser.GetTotalRowCountAsync(pqStream, ct);
                pqStream.Position = 0;
                var parsed = await pqParser.ParseStreamAsync(pqStream, maxRows: null, ct);
                parsedTableCount = parsed.Tables.Count;

                var extractionCtx = new ExtractionContext(ownerId, projectId, jobId, tracked.Url, topic, options, markdownContent);
                var extracted = await extractor.ExtractAsync(parsed, targetColsForExtract, extractionCtx, ct);
                if (extracted.Count > 0 && (options.AutoSchema || columnsHolder.Current.Count == 0))
                {
                    CollectSourceCols(extracted);
                    var disc = extracted.Where(e => e.DiscoveredColumns is { Count: > 0 })
                        .SelectMany(e => e.DiscoveredColumns!)
                        .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                    if (disc.Count > 0)
                        await MergeDiscoveredColumnsAsync(projectId, jobId, disc, columnsHolder, schemaLock, ct);
                }
                foreach (var er in extracted)
                    extractedAll.Add((er, defaultSplit ?? DataSplit.None));
            }
            else
            {
                var parser = parsers.FirstOrDefault(p => p.CanParse(docKind));
                if (parser is null)
                {
                    await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, $"No parser available for format {docKind}.", ct);
                    return;
                }

                ParsedDocument parsed;
                if (contentBytes is null && docKind == DocumentKind.Csv && parser is CsvParser csvParser)
                {
                    await using var fs = storage.OpenRead(storagePathForRead!);
                    parsed = csvParser.ParseStream(fs, baseUri);
                }
                else if (contentBytes is null && docKind == DocumentKind.Jsonl && parser is JsonlParser jsonlParser)
                {
                    await using var fs = storage.OpenRead(storagePathForRead!);
                    parsed = jsonlParser.ParseStream(fs, baseUri);
                }
                else
                {
                    if (contentBytes is null)
                    {
                        await using var fs = storage.OpenRead(storagePathForRead!);
                        using var ms = new MemoryStream();
                        await fs.CopyToAsync(ms, ct);
                        contentBytes = ms.ToArray();
                    }
                    parsed = parser.Parse(contentBytes, baseUri);
                }
                parsedTitle = parsed.Title;
                parsedTextLength = parsed.Text.Length;
                parsedTableCount = parsed.Tables.Count;
                allLinks = parsed.Links;
                combinedTextForFilter = $"{parsed.Title} {parsed.Text}";

                if (!string.IsNullOrWhiteSpace(parsedTitle) && string.IsNullOrWhiteSpace(tracked.Title))
                    tracked.Title = Truncate(parsedTitle, 500);

                // Apply text filters for web sources
                if (tracked.DiscoveryMethod != DiscoveryMethod.Upload && tracked.CollectionMode != CollectionMode.ReadyDatasets)
                {
                    if (options.MinTextLength > 0 && parsedTextLength < options.MinTextLength && parsedTableCount == 0)
                    {
                        await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, $"Text length ({parsedTextLength}) below minimum ({options.MinTextLength}).", ct);
                        return;
                    }
                    if (options.IncludeKeywords.Count > 0 &&
                        !options.IncludeKeywords.Any(kw => !string.IsNullOrWhiteSpace(kw) &&
                                                           combinedTextForFilter.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, "Does not match include keywords.", ct);
                        return;
                    }
                    if (options.ExcludeKeywords.Count > 0 &&
                        options.ExcludeKeywords.Any(kw => !string.IsNullOrWhiteSpace(kw) &&
                                                          combinedTextForFilter.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, "Matched exclude keyword.", ct);
                        return;
                    }
                }

                var extractionCtx = new ExtractionContext(ownerId, projectId, jobId, tracked.Url, topic, options, markdownContent);
                var extracted = await extractor.ExtractAsync(parsed, targetColsForExtract, extractionCtx, ct);
                if (extracted.Count > 0 && (options.AutoSchema || columnsHolder.Current.Count == 0))
                {
                    CollectSourceCols(extracted);
                    var disc = extracted.Where(e => e.DiscoveredColumns is { Count: > 0 })
                        .SelectMany(e => e.DiscoveredColumns!)
                        .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                    if (disc.Count > 0)
                        await MergeDiscoveredColumnsAsync(projectId, jobId, disc, columnsHolder, schemaLock, ct);
                }
                foreach (var er in extracted)
                    extractedAll.Add((er, defaultSplit ?? DataSplit.None));
            }

            // Stage: Parsed
            tracked.ProcessingStage = SourceProcessingStage.Parsed;
            sourceRepo.Update(tracked);
            await uow.SaveChangesAsync(ct);
            await AddEventAsync(jobId, EventLevel.Info,
                $"[Veri ayrıştırıldı] {extractedAll.Count:N0} ham kayıt bulundu ({docKind}).", tracked.Url, ct);

            // Crawl links ONLY for WebCollection/Research with MaxDepth > 0 (NEVER for ReadyDatasets!)
            var newLinksAdded = 0;
            var allowCrawl = jobKind is JobKind.Research or JobKind.WebCollection &&
                             tracked.CollectionMode != CollectionMode.ReadyDatasets &&
                             tracked.Depth < options.MaxDepth &&
                             allLinks.Count > 0 &&
                             baseUri is not null;
            if (allowCrawl)
            {
                newLinksAdded = await EnqueueLinksAsync(
                    allLinks,
                    baseUri!,
                    tracked,
                    projectId,
                    jobId,
                    options,
                    scope.ServiceProvider,
                    ct);
            }

            // Stage: NoDataFound — HTTP 200 without data is NOT Completed!
            if (extractedAll.Count == 0 && newLinksAdded == 0)
            {
                tracked.Status = SourceStatus.NoData;
                tracked.ProcessingStage = SourceProcessingStage.NoDataFound;
                tracked.LockedBy = null;
                tracked.LockedUntil = null;
                tracked.RecordCount = 0;
                tracked.VerifiedRowCount = 0;
                tracked.LastError = "Kaynak açıldı ancak yapılandırılmış veri kaydı bulunamadı.";
                sourceRepo.Update(tracked);
                await uow.SaveChangesAsync(ct);

                await jobRepo.IncrementCountersAsync(jobId, new JobCounterDelta(Processed: 1), ct);
                await AddEventAsync(jobId, EventLevel.Warning,
                    $"[Veri bulunamadı] {tracked.Url} ({docKind}) — 0 kayıt çıkarıldı.", tracked.Url, ct);
                return;
            }

            // Stage: Validating + Chunked 1,000-row batch persistence
            tracked.ProcessingStage = SourceProcessingStage.Validating;
            sourceRepo.Update(tracked);
            await uow.SaveChangesAsync(ct);

            var sourceColumns = sourceDiscoveredColumns.Count > 0
                ? sourceDiscoveredColumns
                : columnsHolder.Current.ToList();
            if (sourceColumns.Count == 0 && extractedAll.Count > 0)
            {
                var keys = extractedAll.Take(100).SelectMany(e => e.Record.Values.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
                sourceColumns = keys.Select(k => new ColumnDefinition
                {
                    Name = k,
                    DisplayName = Domain.Rules.ColumnNameSanitizer.ToDisplayName(k, k),
                    DataType = ColumnTypeInferrer.InferType(extractedAll.Take(100).Select(e => e.Record.Values.TryGetValue(k, out var v) ? v : null))
                }).ToList();
            }

            var currentColumns = options.AutoSchema ? sourceColumns : columnsHolder.Current;
            var insertedCount = 0;
            var malformedCount = 0;
            var suitabilitySamples = new List<Dictionary<string, string?>>(Math.Min(5000, extractedAll.Count));

            if (extractedAll.Count > 0)
            {
                const int BatchSize = 1000;
                var now = _clock.UtcNow;

                // Load existing non-duplicate hashes once for fast O(1) dedupe
                // In AutoSchema mode, scope dedupe strictly to this source so datasets stay isolated.
                var existingHashQuery = db.DatasetRecords.AsNoTracking()
                    .Where(r => r.ProjectId == projectId && !r.IsDuplicate);
                if (options.AutoSchema)
                    existingHashQuery = existingHashQuery.Where(r => r.SourceId == tracked.Id);
                var existingHashList = await existingHashQuery
                    .Select(r => new { r.ContentHash, r.Id })
                    .ToListAsync(ct);
                var existingHashMap = new Dictionary<string, Guid>(existingHashList.Count + extractedAll.Count, StringComparer.Ordinal);
                foreach (var x in existingHashList)
                    existingHashMap.TryAdd(x.ContentHash, x.Id);

                for (var offset = 0; offset < extractedAll.Count; offset += BatchSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = Math.Min(BatchSize, extractedAll.Count - offset);
                    var rawBatch = new List<RawRecord>(count);
                    var procBatch = new List<DatasetRecord>(count);

                    for (var i = offset; i < offset + count; i++)
                    {
                        var (item, rowSplit) = extractedAll[i];
                        if (DataQualityValidator.IsMalformedRow(item.Values))
                        {
                            malformedCount++;
                            continue;
                        }

                        var rawHash = RecordData.ComputeContentHash(item.Values);
                        var rawEntity = new RawRecord
                        {
                            ProjectId = projectId,
                            SourceId = tracked.Id,
                            SourceFetchId = fetch.Id,
                            DataJson = RecordData.Serialize(item.Values),
                            ExtractorKind = item.ExtractorKind,
                            ContentHash = rawHash,
                            CreatedAt = now
                        };
                        rawBatch.Add(rawEntity);

                        var (normalizedValues, _, _) = DataQualityValidator.NormalizeAndAudit(item.Values, currentColumns);
                        if (suitabilitySamples.Count < 5000)
                            suitabilitySamples.Add(normalizedValues);
                        var procHash = RecordData.ComputeContentHash(normalizedValues);
                        var isDup = existingHashMap.TryGetValue(procHash, out var dupOfId);

                        var procEntity = new DatasetRecord
                        {
                            ProjectId = projectId,
                            SourceId = tracked.Id,
                            RawRecordId = rawEntity.Id,
                            DataJson = RecordData.Serialize(normalizedValues),
                            ContentHash = procHash,
                            IsDuplicate = isDup,
                            DuplicateOfId = isDup ? dupOfId : null,
                            Split = rowSplit,
                            CreatedAt = now,
                            UpdatedAt = now
                        };
                        procBatch.Add(procEntity);

                        if (!isDup)
                            existingHashMap[procHash] = procEntity.Id;
                    }

                    if (rawBatch.Count > 0)
                    {
                        db.RawRecords.AddRange(rawBatch);
                        db.DatasetRecords.AddRange(procBatch);
                        await db.SaveChangesAsync(ct);
                        insertedCount += procBatch.Count;
                        await jobRepo.IncrementCountersAsync(jobId, new JobCounterDelta(Records: procBatch.Count), ct);

                        // Detach tracked entities to keep memory flat on 50k–500k row datasets
                        foreach (var e in rawBatch) db.Entry(e).State = EntityState.Detached;
                        foreach (var e in procBatch) db.Entry(e).State = EntityState.Detached;
                    }
                }
            }

            // Stage: Completed — persist per-source columns & ML/DL suitability analysis
            tracked.Status = SourceStatus.Done;
            tracked.ProcessingStage = SourceProcessingStage.Completed;
            tracked.LockedBy = null;
            tracked.LockedUntil = null;
            tracked.LastError = null;
            tracked.RecordCount = insertedCount;
            tracked.VerifiedRowCount = insertedCount;
            tracked.MalformedRowCount = malformedCount;
            if (sourceColumns.Count > 0)
                tracked.SetColumns(sourceColumns);
            if (insertedCount > 0)
            {
                var suit = DatasetSuitabilityAnalyzer.Analyze(tracked, topic, sourceColumns, suitabilitySamples, insertedCount);
                tracked.SuitabilityJson = DatasetSuitabilityAnalyzer.Serialize(suit);
            }
            sourceRepo.Update(tracked);
            await uow.SaveChangesAsync(ct);

            if (tracked.DatasetCandidateId.HasValue)
            {
                var candRepo = scope.ServiceProvider.GetService<IDatasetCandidateRepository>();
                var cand = candRepo is not null ? await candRepo.GetByIdAsync(tracked.DatasetCandidateId.Value, ct) : null;
                if (cand is not null)
                {
                    cand.ReviewStatus = CandidateReviewStatus.Completed;
                    cand.ProcessingStage = SourceProcessingStage.Completed;
                    cand.ImportedRecordCount += insertedCount;
                    cand.VerifiedRowCount = (cand.VerifiedRowCount ?? 0) + insertedCount;
                    cand.LastError = null;
                    cand.UpdatedAt = _clock.UtcNow;
                    candRepo!.Update(cand);
                    await uow.SaveChangesAsync(ct);
                }
            }

            await jobRepo.IncrementCountersAsync(jobId, new JobCounterDelta(
                Discovered: newLinksAdded,
                Processed: 1,
                Succeeded: 1), ct);

            var verifyNote = verifiedSourceRowCount.HasValue ? $" (dosya satır: {verifiedSourceRowCount.Value:N0})" : "";
            var malNote = malformedCount > 0 ? $", hatalı elenen: {malformedCount}" : "";
            await AddEventAsync(jobId, EventLevel.Success,
                $"[Tamamlandı] {tracked.Url} ({docKind}) — {insertedCount:N0} doğrulanmış kayıt{verifyNote}{malNote}.",
                tracked.Url, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error processing source {Url} for job {JobId}.", tracked.Url, jobId);
            await HandleFetchFailureAsync(
                tracked, sourceRepo, jobRepo, uow,
                ex.Message,
                isTransient: false,
                maxAttempts,
                effectiveDelayMs,
                ct);
        }
    }

    private async Task<int> EnqueueLinksAsync(
        List<string> rawLinks,
        Uri baseUri,
        Source parent,
        Guid projectId,
        Guid jobId,
        ResearchOptions options,
        IServiceProvider sp,
        CancellationToken ct)
    {
        var sources = sp.GetRequiredService<ISourceRepository>();
        var normalizer = sp.GetRequiredService<IUrlNormalizer>();

        var currentTotal = await sources.CountAsync(jobId: jobId, ct: ct);
        if (currentTotal >= options.MaxSources)
            return 0;

        var added = 0;
        var domainCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLink in rawLinks)
        {
            if (currentTotal + added >= options.MaxSources)
                break;

            var abs = normalizer.ResolveAbsolute(baseUri, rawLink);
            if (string.IsNullOrWhiteSpace(abs) || !normalizer.TryNormalize(abs, out var normalized, out var domain))
                continue;

            if (!Uri.TryCreate(abs, UriKind.Absolute, out var candUri))
                continue;

            if (!CrawlLinkFilter.ShouldFollow(baseUri, candUri, options))
                continue;

            if (options.SameDomainOnly && !string.Equals(domain, parent.Domain, StringComparison.OrdinalIgnoreCase))
                continue;

            if (options.UrlIncludePatterns.Count > 0 && !options.UrlIncludePatterns.Any(p => MatchesPattern(normalized, p)))
                continue;

            if (options.UrlExcludePatterns.Count > 0 && options.UrlExcludePatterns.Any(p => MatchesPattern(normalized, p)))
                continue;

            if (!domainCounts.TryGetValue(domain, out var dCount))
            {
                dCount = await sources.CountByDomainAsync(jobId, domain, ct);
                domainCounts[domain] = dCount;
            }
            if (dCount >= options.MaxPagesPerDomain)
                continue;

            var child = new Source
            {
                ProjectId = projectId,
                JobId = jobId,
                Url = abs,
                NormalizedUrl = normalized,
                Domain = domain,
                DiscoveryMethod = DiscoveryMethod.Crawl,
                Depth = parent.Depth + 1,
                Status = SourceStatus.Pending,
                CreatedAt = _clock.UtcNow
            };

            if (await sources.AddIfNewAsync(child, ct))
            {
                added++;
                domainCounts[domain] = dCount + 1;
            }
        }

        return added;
    }

    private async Task MarkSkippedAsync(
        Source source,
        ISourceRepository sourceRepo,
        IResearchJobRepository jobRepo,
        IUnitOfWork uow,
        string reason,
        CancellationToken ct)
    {
        source.Status = SourceStatus.Skipped;
        source.LockedBy = null;
        source.LockedUntil = null;
        source.LastError = Truncate(reason, 2000);
        sourceRepo.Update(source);
        await uow.SaveChangesAsync(ct);

        await jobRepo.IncrementCountersAsync(source.JobId, new JobCounterDelta(Processed: 1), ct);
        await AddEventAsync(source.JobId, EventLevel.Warning, $"Skipped: {reason}", source.Url, ct);
    }

    private async Task HandleFetchFailureAsync(
        Source source,
        ISourceRepository sourceRepo,
        IResearchJobRepository jobRepo,
        IUnitOfWork uow,
        string error,
        bool isTransient,
        int maxAttempts,
        int effectiveDelayMs,
        CancellationToken ct)
    {
        source.Attempts++;
        source.LockedBy = null;
        source.LockedUntil = null;
        source.LastError = Truncate(error, 2000);

        if (isTransient && source.Attempts < maxAttempts)
        {
            var backoffSeconds = Math.Min(60, Math.Pow(2, source.Attempts) * (effectiveDelayMs == 0 ? 1 : 5));
            source.Status = SourceStatus.Pending;
            source.NextAttemptAt = _clock.UtcNow.AddSeconds(backoffSeconds);
            sourceRepo.Update(source);
            await uow.SaveChangesAsync(ct);

            await AddEventAsync(source.JobId, EventLevel.Warning,
                $"Transient failure (attempt {source.Attempts}/{maxAttempts}), retrying in {backoffSeconds:0}s: {error}",
                source.Url, ct);
        }
        else
        {
            source.Status = SourceStatus.Failed;
            source.ProcessingStage = SourceProcessingStage.Failed;
            source.NextAttemptAt = null;
            sourceRepo.Update(source);
            await uow.SaveChangesAsync(ct);

            await jobRepo.IncrementCountersAsync(source.JobId, new JobCounterDelta(Processed: 1, Failed: 1), ct);
            await AddEventAsync(source.JobId, EventLevel.Error, $"[Başarısız] {error}", source.Url, ct);
        }
    }

    private async Task FinalizeJobAsync(
        Guid jobId,
        Guid projectId,
        Guid ownerId,
        string instanceId,
        ResearchJobStatus status,
        string? stopReason,
        string? lastError)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditLogger>();
            var projects = scope.ServiceProvider.GetRequiredService<IProjectRepository>();

            await jobs.ReleaseAsync(jobId, instanceId, status, stopReason, Truncate(lastError, 4000), CancellationToken.None);

            var level = status == ResearchJobStatus.Failed ? EventLevel.Error : EventLevel.Info;
            var msg = status switch
            {
                ResearchJobStatus.Completed => stopReason switch
                {
                    "DurationLimit" => "Araştırma tamamlandı (süre limitine ulaşıldı).",
                    "DatasetLimitReached" => "Araştırma tamamlandı (hedef veri seti sayısına ulaşıldı).",
                    _ => "Job completed."
                },
                ResearchJobStatus.Paused => "Job paused.",
                ResearchJobStatus.Stopped => "Job stopped.",
                ResearchJobStatus.Failed => $"Job failed: {lastError}",
                _ => $"Job transitioned to {status}."
            };
            await AddEventAsync(jobId, level, msg, null, CancellationToken.None);

            await audit.LogAsActorAsync(
                ownerId == Guid.Empty ? null : ownerId,
                "system",
                isSystem: true,
                $"job.{status.ToString().ToLowerInvariant()}",
                "ResearchJob",
                jobId.ToString(),
                projectId == Guid.Empty ? null : projectId,
                new { status = status.ToString(), stopReason, error = lastError },
                CancellationToken.None);

            await _notifier.StatusAsync(new JobStatusDto(jobId, projectId, status, stopReason, lastError, _clock.UtcNow), CancellationToken.None);
            var proj = projectId != Guid.Empty ? await projects.GetByIdAsync(projectId, CancellationToken.None) : null;
            if (proj is not null)
                await _notifier.DashboardChangedAsync(proj.OwnerId, CancellationToken.None);
            else if (ownerId != Guid.Empty)
                await _notifier.DashboardChangedAsync(ownerId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed finalizing job {JobId}.", jobId);
        }
    }

    private async Task AddEventAsync(Guid jobId, EventLevel level, string message, string? url, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var events = scope.ServiceProvider.GetRequiredService<IJobEventRepository>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            var evt = new JobEvent
            {
                JobId = jobId,
                Timestamp = _clock.UtcNow,
                Level = level,
                Message = Truncate(message, 4000) ?? string.Empty,
                Url = Truncate(url, 2048),
                CreatedAt = _clock.UtcNow
            };
            await events.AddAsync(evt, ct);
            await uow.SaveChangesAsync(ct);

            await _notifier.EventAsync(new JobEventDto(evt.Id, evt.JobId, evt.Timestamp, evt.Level, evt.Message, evt.Url), ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed writing job event for {JobId}.", jobId);
        }
    }

    private async Task EmitProgressAsync(Guid jobId, ProgressThrottle throttle, bool force)
    {
        var nowTick = Environment.TickCount64;
        var prev = Interlocked.Read(ref throttle.LastTick);
        if (!force && nowTick - prev < 500)
            return;

        if (!force && Interlocked.CompareExchange(ref throttle.LastTick, nowTick, prev) != prev)
            return;

        if (force)
            Interlocked.Exchange(ref throttle.LastTick, nowTick);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IResearchJobRepository>();
            var job = await jobs.GetByIdAsync(jobId, CancellationToken.None);
            if (job is null)
                return;

            var options = job.GetOptions();
            var pct = job.Status == ResearchJobStatus.Completed
                ? 100.0
                : job.DiscoveredCount > 0
                    ? Math.Round(Math.Min(99.0, (double)job.ProcessedCount / job.DiscoveredCount * 100.0), 1)
                    : 0.0;

            await _notifier.ProgressAsync(new JobProgressDto(
                job.Id,
                job.ProjectId,
                job.Status,
                job.RequestedAction,
                job.ElapsedSeconds,
                options.DurationMinutes,
                job.DiscoveredCount,
                job.ProcessedCount,
                job.SucceededCount,
                job.FailedCount,
                job.RecordCount,
                pct,
                _clock.UtcNow), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed emitting progress for job {JobId}.", jobId);
        }
    }

    private static bool IsLikelyHtml(string url, string? contentType, byte[] content)
    {
        if (!string.IsNullOrWhiteSpace(contentType) && contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
            return true;
        var sample = Encoding.UTF8.GetString(content, 0, Math.Min(content.Length, 512));
        return sample.Contains("<html", StringComparison.OrdinalIgnoreCase) || sample.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase);
    }

    private static int EstimateVisibleTextLength(byte[] htmlBytes)
    {
        var html = Encoding.UTF8.GetString(htmlBytes);
        var noScripts = Regex.Replace(html, "<(script|style)[^>]*>.*?</\\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(200));
        var noTags = Regex.Replace(noScripts, "<[^>]+>", " ", RegexOptions.None, TimeSpan.FromMilliseconds(200));
        var collapsed = Regex.Replace(noTags, "\\s+", " ", RegexOptions.None, TimeSpan.FromMilliseconds(200)).Trim();
        return collapsed.Length;
    }

    private static bool MatchesPattern(string url, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;

        var trimmed = pattern.Trim();
        if (!trimmed.Contains('*') && !trimmed.Contains('?'))
            return url.Contains(trimmed, StringComparison.OrdinalIgnoreCase);

        var regexPattern = "^.*" + Regex.Escape(trimmed).Replace("\\*", ".*").Replace("\\?", ".") + ".*$";
        return Regex.IsMatch(url, regexPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    }

    private static string? Truncate(string? value, int maxLen)
        => value is null || value.Length <= maxLen ? value : value[..maxLen];

    private sealed class ProgressThrottle
    {
        public long LastTick;
    }

    private sealed class ColumnsHolder
    {
        public volatile IReadOnlyList<ColumnDefinition> Current = [];
    }

    private async Task MergeDiscoveredColumnsAsync(
        Guid projectId,
        Guid jobId,
        List<ColumnDefinition> discovered,
        ColumnsHolder columnsHolder,
        SemaphoreSlim schemaLock,
        CancellationToken ct)
    {
        await schemaLock.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var projects = scope.ServiceProvider.GetRequiredService<IProjectRepository>();
            var schemas = scope.ServiceProvider.GetRequiredService<ISchemaRepository>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            var project = await projects.GetByIdAsync(projectId, ct);
            if (project is null)
                return;

            var latest = project.CurrentSchemaId.HasValue
                ? await schemas.GetByIdAsync(project.CurrentSchemaId.Value, ct)
                : await schemas.GetLatestAsync(projectId, ct);

            var existingCols = latest?.GetColumns() ?? [];
            var existingNames = new HashSet<string>(existingCols.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
            var added = new List<ColumnDefinition>();

            foreach (var col in discovered)
            {
                if (existingCols.Count >= 100)
                    break;
                if (existingNames.Add(col.Name))
                {
                    existingCols.Add(col);
                    added.Add(col);
                }
            }

            if (added.Count == 0)
            {
                columnsHolder.Current = existingCols;
                return;
            }

            await uow.ExecuteInTransactionAsync(async innerCt =>
            {
                if (latest is not null && latest.Version == 1 && latest.GetColumns().Count == 0)
                {
                    latest.SetColumns(existingCols);
                    db.DatasetSchemas.Update(latest);
                    await uow.SaveChangesAsync(innerCt);
                }
                else
                {
                    var nextVersion = ((await schemas.GetLatestAsync(projectId, innerCt))?.Version ?? 0) + 1;
                    var newSchema = new DatasetSchema
                    {
                        ProjectId = projectId,
                        Version = nextVersion,
                        CreatedAt = _clock.UtcNow
                    };
                    newSchema.SetColumns(existingCols);

                    // Save DatasetSchema FIRST so ResearchJobs.SchemaId FK (23503) is strictly satisfied!
                    await schemas.AddAsync(newSchema, innerCt);
                    await uow.SaveChangesAsync(innerCt);

                    if (await schemas.ExistsAsync(newSchema.Id, projectId, innerCt))
                    {
                        project.CurrentSchemaId = newSchema.Id;
                        project.UpdatedAt = _clock.UtcNow;
                        projects.Update(project);
                        await uow.SaveChangesAsync(innerCt);

                        await db.ResearchJobs
                            .Where(j => j.Id == jobId)
                            .ExecuteUpdateAsync(s => s.SetProperty(j => j.SchemaId, (Guid?)newSchema.Id), innerCt);
                    }
                }
            }, ct);

            columnsHolder.Current = existingCols;
            var preview = string.Join(", ", added.Take(8).Select(c => c.Name));
            if (added.Count > 8) preview += ", ...";
            await AddEventAsync(jobId, EventLevel.Info, $"Otomatik şema güncellendi (+{added.Count} sütun, toplam {existingCols.Count}): {preview}", null, ct);
        }
        finally
        {
            schemaLock.Release();
        }
    }

    private static async Task<string> UpgradeDatasetUrlAsync(
        string url,
        Search.HuggingFaceDatasetProvider? hfProvider,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        // GitHub blob URL -> raw.githubusercontent.com
        if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 5 && string.Equals(segments[2], "blob", StringComparison.OrdinalIgnoreCase))
            {
                var owner = segments[0];
                var repo = segments[1];
                var branch = segments[3];
                var filePath = string.Join('/', segments.Skip(4));
                return $"https://raw.githubusercontent.com/{owner}/{repo}/{branch}/{filePath}";
            }
        }

        // Hugging Face dataset page -> direct Parquet or datasets-server /rows JSON
        if (hfProvider is not null &&
            string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase) &&
            !uri.AbsolutePath.Contains("/resolve/", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 3 && string.Equals(segments[0], "datasets", StringComparison.OrdinalIgnoreCase))
            {
                var datasetId = $"{segments[1]}/{segments[2]}";
                var resolved = await hfProvider.TryResolveDatasetUrlAsync(datasetId, ct);
                if (!string.IsNullOrWhiteSpace(resolved))
                    return resolved;
            }
        }

        return url;
    }

    private static string? LookupSplitHint(Dictionary<string, string>? map, params string[] keys)
    {
        if (map is null || map.Count == 0) return null;
        foreach (var k in keys)
        {
            if (!string.IsNullOrWhiteSpace(k) && map.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim().ToLowerInvariant();
        }
        return null;
    }

    private static DataSplit? ParseSplitHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return null;
        return hint.Trim().ToLowerInvariant() switch
        {
            "train" or "training" => DataSplit.Train,
            "val" or "valid" or "validation" or "dev" => DataSplit.Validation,
            "test" or "testing" or "eval" => DataSplit.Test,
            _ => null
        };
    }

    private sealed class StopState
    {
        private readonly object _lock = new();
        public ResearchJobStatus? Status { get; private set; }
        public string? Reason { get; private set; }

        public void TrySet(ResearchJobStatus status, string reason)
        {
            lock (_lock)
            {
                if (!Status.HasValue)
                {
                    Status = status;
                    Reason = reason;
                }
            }
        }
    }
}
