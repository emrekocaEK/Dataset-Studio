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
                var schema = await schemas.GetByIdAsync(job.SchemaId, jobCts.Token)
                             ?? await schemas.GetLatestAsync(job.ProjectId, jobCts.Token);

                ownerId = job.CreatedById;
                projectId = job.ProjectId;
                schemaId = job.SchemaId;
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
                if (!isSeeded && jobKind == JobKind.Research)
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
                DiscoveryMethod = DiscoveryMethod.UserInput,
                Depth = 0,
                Status = SourceStatus.Pending,
                CreatedAt = _clock.UtcNow
            };

            if (await sources.AddIfNewAsync(src, ct))
                addedCount++;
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
                var maxDiscover = Math.Max(1, Math.Min(30, options.MaxSources - addedCount));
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
                    if (addedCount >= options.MaxSources)
                        break;

                    if (!normalizer.TryNormalize(hit.Url, out var normalized, out var domain))
                        continue;

                    var method = hit.Method ?? hit.Provider switch
                    {
                        ProviderKind.Tavily => DiscoveryMethod.Tavily,
                        ProviderKind.Firecrawl => DiscoveryMethod.Firecrawl,
                        _ => DiscoveryMethod.GeminiSearch
                    };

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
                if (options.DurationMinutes is > 0 && job.ElapsedSeconds >= options.DurationMinutes.Value * 60L)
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
            byte[] contentBytes;
            string? contentType = tracked.ContentType;
            SourceFetch fetch;
            Uri? baseUri = null;
            string? markdownContent = null;

            if (tracked.DiscoveryMethod == DiscoveryMethod.Upload || tracked.Url.StartsWith("upload://", StringComparison.OrdinalIgnoreCase))
            {
                var latestFetch = await sourceRepo.GetLatestFetchAsync(tracked.Id, ct);
                if (latestFetch is null || string.IsNullOrWhiteSpace(latestFetch.StoragePath) || !storage.Exists(latestFetch.StoragePath))
                {
                    throw new InvalidOperationException("Uploaded file not found in storage.");
                }

                await using var stream = storage.OpenRead(latestFetch.StoragePath);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct);
                contentBytes = ms.ToArray();
                contentType = latestFetch.ContentType ?? tracked.ContentType;
                fetch = latestFetch;
            }
            else
            {
                baseUri = new Uri(tracked.Url);

                // Robots.txt check
                if (options.RespectRobotsTxt)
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
                    Sha256 = sha,
                    StoragePath = storagePath,
                    DurationMs = fetchResult.DurationMs,
                    FetchMethod = fetchMethod,
                    CreatedAt = _clock.UtcNow
                };
                await sourceRepo.AddFetchAsync(fetch, ct);
                await uow.SaveChangesAsync(ct);

                if (!string.IsNullOrWhiteSpace(fetchResult.FinalUrl) && Uri.TryCreate(fetchResult.FinalUrl, UriKind.Absolute, out var finalUri))
                    baseUri = finalUri;
            }

            // Detect document format (always prefer URL/filename extension over page Title!)
            var docKind = detector.Detect(
                tracked.Url,
                contentType,
                contentBytes.AsSpan(0, Math.Min(contentBytes.Length, 4096)));

            tracked.ContentType = Truncate(contentType, 255);
            tracked.DocumentKind = docKind;

            var isAllowedFormat = tracked.DiscoveryMethod == DiscoveryMethod.Upload
                                  || options.AllowedFormats.Contains(docKind)
                                  || (docKind == DocumentKind.Text && options.AllowedFormats.Contains(DocumentKind.Html));

            if (!isAllowedFormat)
            {
                await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, $"Format {docKind} not in allowed formats.", ct);
                return;
            }

            var parser = parsers.FirstOrDefault(p => p.CanParse(docKind));
            if (parser is null)
            {
                await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, $"No parser available for format {docKind}.", ct);
                return;
            }

            var parsed = parser.Parse(contentBytes, baseUri);
            if (!string.IsNullOrWhiteSpace(parsed.Title))
                tracked.Title = Truncate(parsed.Title, 500);

            // Apply text filters for web sources
            if (tracked.DiscoveryMethod != DiscoveryMethod.Upload)
            {
                var combinedText = $"{parsed.Title} {parsed.Text}";
                if (options.MinTextLength > 0 && parsed.Text.Length < options.MinTextLength && parsed.Tables.Count == 0)
                {
                    await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, $"Text length ({parsed.Text.Length}) below minimum ({options.MinTextLength}).", ct);
                    return;
                }

                if (options.IncludeKeywords.Count > 0 &&
                    !options.IncludeKeywords.Any(kw => !string.IsNullOrWhiteSpace(kw) &&
                                                       combinedText.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, "Does not match include keywords.", ct);
                    return;
                }

                if (options.ExcludeKeywords.Count > 0 &&
                    options.ExcludeKeywords.Any(kw => !string.IsNullOrWhiteSpace(kw) &&
                                                      combinedText.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    await MarkSkippedAsync(tracked, sourceRepo, jobRepo, uow, "Matched exclude keyword.", ct);
                    return;
                }
            }

            // Extract records
            var currentColumns = columnsHolder.Current;
            var extractionCtx = new ExtractionContext(ownerId, projectId, jobId, tracked.Url, topic, options, markdownContent);
            var extracted = await extractor.ExtractAsync(parsed, currentColumns, extractionCtx, ct);

            // Auto-schema evolution: merge any newly discovered columns into the project's schema!
            if (extracted.Count > 0 && (options.AutoSchema || currentColumns.Count == 0))
            {
                var discoveredBatch = extracted
                    .Where(e => e.DiscoveredColumns is { Count: > 0 })
                    .SelectMany(e => e.DiscoveredColumns!)
                    .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                if (discoveredBatch.Count > 0)
                {
                    await MergeDiscoveredColumnsAsync(projectId, jobId, discoveredBatch, columnsHolder, schemaLock, ct);
                    currentColumns = columnsHolder.Current;
                }
            }

            var insertedCount = 0;
            if (extracted.Count > 0)
            {
                var rawEntities = new List<RawRecord>(extracted.Count);
                var procEntities = new List<DatasetRecord>(extracted.Count);
                var coercedList = new List<(RawRecord Raw, Dictionary<string, string?> Values, string Hash)>(extracted.Count);
                var now = _clock.UtcNow;

                foreach (var item in extracted)
                {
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
                    rawEntities.Add(rawEntity);

                    var coerced = currentColumns.Count > 0 ? ValueCoercer.CoerceRecord(item.Values, currentColumns) : new Dictionary<string, string?>(item.Values);
                    var procHash = RecordData.ComputeContentHash(coerced);
                    coercedList.Add((rawEntity, coerced, procHash));
                }

                var candidateHashes = coercedList.Select(x => x.Hash).Distinct().ToList();
                var existingHashMap = await db.DatasetRecords.AsNoTracking()
                    .Where(r => r.ProjectId == projectId && candidateHashes.Contains(r.ContentHash) && !r.IsDuplicate)
                    .GroupBy(r => r.ContentHash)
                    .Select(g => new { Hash = g.Key, FirstId = g.OrderBy(x => x.CreatedAt).Select(x => x.Id).First() })
                    .ToDictionaryAsync(x => x.Hash, x => x.FirstId, ct);

                foreach (var (raw, values, hash) in coercedList)
                {
                    var isDup = existingHashMap.TryGetValue(hash, out var dupOfId);
                    var rec = new DatasetRecord
                    {
                        ProjectId = projectId,
                        RawRecordId = raw.Id,
                        DataJson = RecordData.Serialize(values),
                        ContentHash = hash,
                        IsDuplicate = isDup,
                        DuplicateOfId = isDup ? dupOfId : null,
                        Split = DataSplit.None,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    procEntities.Add(rec);
                    if (!isDup)
                        existingHashMap[hash] = rec.Id;
                }

                await rawRepo.AddRangeAsync(rawEntities, ct);
                await recordRepo.AddRangeAsync(procEntities, ct);
                insertedCount = procEntities.Count;
            }

            // Crawl links if allowed
            var newLinksAdded = 0;
            if (jobKind == JobKind.Research && tracked.Depth < options.MaxDepth && parsed.Links.Count > 0 && baseUri is not null)
            {
                newLinksAdded = await EnqueueLinksAsync(
                    parsed.Links,
                    baseUri,
                    tracked,
                    projectId,
                    jobId,
                    options,
                    scope.ServiceProvider,
                    ct);
            }

            tracked.Status = SourceStatus.Done;
            tracked.LockedBy = null;
            tracked.LockedUntil = null;
            tracked.LastError = null;
            tracked.RecordCount = insertedCount;
            sourceRepo.Update(tracked);
            await uow.SaveChangesAsync(ct);

            await jobRepo.IncrementCountersAsync(jobId, new JobCounterDelta(
                Discovered: newLinksAdded,
                Processed: 1,
                Succeeded: 1,
                Records: insertedCount), ct);

            await AddEventAsync(jobId, EventLevel.Success,
                $"Processed {tracked.Url} ({docKind}) — {insertedCount} record(s).",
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
            source.NextAttemptAt = null;
            sourceRepo.Update(source);
            await uow.SaveChangesAsync(ct);

            await jobRepo.IncrementCountersAsync(source.JobId, new JobCounterDelta(Processed: 1, Failed: 1), ct);
            await AddEventAsync(source.JobId, EventLevel.Error, $"Failed: {error}", source.Url, ct);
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
                ResearchJobStatus.Completed => stopReason == "DurationLimit" ? "Job completed (duration limit reached)." : "Job completed.",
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

            if (latest is not null && latest.Version == 1 && latest.GetColumns().Count == 0)
            {
                latest.SetColumns(existingCols);
                db.DatasetSchemas.Update(latest);
            }
            else
            {
                var nextVersion = ((await schemas.GetLatestAsync(projectId, ct))?.Version ?? 0) + 1;
                var newSchema = new DatasetSchema
                {
                    ProjectId = projectId,
                    Version = nextVersion,
                    CreatedAt = _clock.UtcNow
                };
                newSchema.SetColumns(existingCols);
                await schemas.AddAsync(newSchema, ct);
                project.CurrentSchemaId = newSchema.Id;
                await db.ResearchJobs
                    .Where(j => j.Id == jobId)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.SchemaId, newSchema.Id), ct);
            }

            project.UpdatedAt = _clock.UtcNow;
            projects.Update(project);
            await uow.SaveChangesAsync(ct);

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
