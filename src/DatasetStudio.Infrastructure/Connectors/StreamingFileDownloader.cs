using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Research;
using DatasetStudio.Infrastructure.Search;
using Microsoft.Extensions.Options;

namespace DatasetStudio.Infrastructure.Connectors;

public sealed record StreamingDownloadRequest(
    Uri Uri,
    Guid ProjectId,
    Guid FetchId,
    string? OriginalFileName = null,
    long? ExpectedSizeBytes = null,
    string? ExpectedChecksum = null,
    long MaxBytes = 1024L * 1024 * 1024,
    int TimeoutSeconds = 600,
    string? KaggleCredential = null,
    string UserAgent = "DatasetStudio/1.0",
    Guid? SourceId = null,
    int ReadIdleTimeoutSeconds = 60,
    int MaxRetries = 3,
    int BaseRetryDelayMs = 1000);

public sealed record StreamingDownloadResult(
    bool Success,
    int? StatusCode,
    string? ContentType,
    string FinalUrl,
    string? StoragePath,
    string? FileName,
    long ByteSize,
    long BytesDownloaded,
    long? TotalBytes,
    string? Sha256,
    string? ETag,
    int DurationMs,
    bool Resumed,
    bool IsTransient,
    string? Error);

public sealed partial class StreamingFileDownloader
{
    public const string HttpClientName = "DatasetStudio.Downloader";
    private const int BufferSize = 81920;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAppPaths _paths;
    private readonly SemaphoreSlim _globalGate;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _partLocks = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"[^a-zA-Z0-9._-]+")]
    private static partial Regex UnsafeFileNameChars();

    public StreamingFileDownloader(
        IHttpClientFactory httpClientFactory,
        IAppPaths paths,
        IOptions<ResearchOptionsConfig>? config = null)
    {
        _httpClientFactory = httpClientFactory;
        _paths = paths;
        var maxConcurrent = Math.Clamp(config?.Value.MaxConcurrentDownloads ?? 3, 1, 16);
        _globalGate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    public async Task<StreamingDownloadResult> DownloadToStorageAsync(
        StreamingDownloadRequest request,
        Func<long, long?, Task>? onProgress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (request.Uri.Scheme != Uri.UriSchemeHttp && request.Uri.Scheme != Uri.UriSchemeHttps)
        {
            return Fail(request.Uri.ToString(), null, "Yalnızca HTTP ve HTTPS bağlantıları desteklenir.", false, (int)sw.ElapsedMilliseconds);
        }

        // Collision-free per-source (or per-fetch) temporary .part file path so concurrent downloads never touch the same file,
        // while retries for the SAME SourceId + URL cleanly reuse and resume the SAME .part file!
        var projectDir = Path.Combine(_paths.RawDir, request.ProjectId.ToString("N"));
        var ownerKey = (request.SourceId.HasValue && request.SourceId.Value != Guid.Empty
            ? request.SourceId.Value
            : request.FetchId).ToString("N");
        var urlHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.Uri.AbsoluteUri)))[..16];
        var partPath = Path.Combine(projectDir, $"{ownerKey}_{urlHash}.part");
        var metaPath = partPath + ".meta.json";

        var partLock = _partLocks.GetOrAdd(partPath, _ => new SemaphoreSlim(1, 1));
        var maxAttempts = Math.Clamp(request.MaxRetries, 1, 8);
        var baseDelayMs = Math.Clamp(request.BaseRetryDelayMs, 50, 30_000);
        var anyResumed = false;
        StreamingDownloadResult? lastFailure = null;

        await _globalGate.WaitAsync(ct);
        try
        {
            await partLock.WaitAsync(ct);
            try
            {
                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(projectDir);

                    var attemptResult = await ExecuteSingleAttemptAsync(
                        request,
                        projectDir,
                        partPath,
                        metaPath,
                        sw,
                        onProgress,
                        ct);

                    if (attemptResult.Resumed)
                        anyResumed = true;

                    if (attemptResult.Success)
                    {
                        return anyResumed && !attemptResult.Resumed
                            ? attemptResult with { Resumed = true }
                            : attemptResult;
                    }

                    lastFailure = attemptResult;
                    if (!attemptResult.IsTransient || attempt >= maxAttempts)
                        break;

                    var backoffMs = Math.Min(30_000, baseDelayMs * (int)Math.Pow(2, attempt - 1));
                    var jitterMs = Random.Shared.Next(50, Math.Max(100, backoffMs / 4));
                    await Task.Delay(backoffMs + jitterMs, ct);
                }

                // Clean up zero-byte orphan temp files on terminal failure, preserve meaningful partial files for future resume.
                if (File.Exists(partPath) && new FileInfo(partPath).Length == 0)
                {
                    TryDelete(partPath);
                    TryDelete(metaPath);
                }

                return lastFailure ?? Fail(request.Uri.AbsoluteUri, null, "İndirme başarısız.", false, (int)sw.ElapsedMilliseconds);
            }
            finally
            {
                partLock.Release();
                if (partLock.CurrentCount == 1)
                    _partLocks.TryRemove(partPath, out _);
            }
        }
        finally
        {
            _globalGate.Release();
        }
    }

    private async Task<StreamingDownloadResult> ExecuteSingleAttemptAsync(
        StreamingDownloadRequest request,
        string projectDir,
        string partPath,
        string metaPath,
        Stopwatch sw,
        Func<long, long?, Task>? onProgress,
        CancellationToken ct)
    {
        using var attemptTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attemptTimeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, request.TimeoutSeconds)));

        var client = _httpClientFactory.CreateClient(HttpClientName);

        try
        {
            Directory.CreateDirectory(projectDir);

            // Inspect existing partial download for Range resume
            long existingBytes = 0;
            string? previousETag = null;
            long? previousTotal = null;
            if (File.Exists(partPath))
            {
                existingBytes = new FileInfo(partPath).Length;
                if (File.Exists(metaPath))
                {
                    try
                    {
                        var meta = JsonSerializer.Deserialize<PartMeta>(await File.ReadAllTextAsync(metaPath, attemptTimeoutCts.Token));
                        previousETag = meta?.ETag;
                        previousTotal = meta?.TotalBytes;
                    }
                    catch { /* ignore corrupt meta */ }
                }

                if (previousTotal.HasValue && previousTotal.Value > 0 && existingBytes > previousTotal.Value)
                {
                    // Corrupt oversized partial file -> restart cleanly
                    TryDelete(partPath);
                    TryDelete(metaPath);
                    existingBytes = 0;
                    previousETag = null;
                }
            }

            // Follow redirects manually so Authorization headers (e.g. Kaggle) are NEVER leaked cross-origin!
            var (response, finalUrl, authError) = await SendWithSafeRedirectsAsync(
                client, request.Uri, existingBytes, previousETag, request.KaggleCredential, request.UserAgent, attemptTimeoutCts.Token);

            if (authError is not null || response is null)
                return Fail(finalUrl, authError is not null ? 401 : null, authError ?? "Yanıt alınamadı.", false, (int)sw.ElapsedMilliseconds);

            using (response)
            {
                var statusCode = (int)response.StatusCode;

                if (statusCode == (int)HttpStatusCode.Unauthorized || statusCode == (int)HttpStatusCode.Forbidden)
                {
                    return Fail(finalUrl, statusCode, $"Kaynak erişim için kimlik doğrulaması gerektiriyor (HTTP {statusCode}).", false, (int)sw.ElapsedMilliseconds);
                }

                // 416 Range Not Satisfiable => start fresh from byte 0
                if (statusCode == (int)HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
                {
                    TryDelete(partPath);
                    TryDelete(metaPath);
                    var retry = await SendWithSafeRedirectsAsync(client, request.Uri, 0, null, request.KaggleCredential, request.UserAgent, attemptTimeoutCts.Token);
                    using var freshResp = retry.Response;
                    if (freshResp is null || !freshResp.IsSuccessStatusCode)
                    {
                        var retryCode = freshResp is null ? (int?)null : (int)freshResp.StatusCode;
                        var isTransient = retryCode is null or 429 || retryCode >= 500;
                        return Fail(retry.FinalUrl, retryCode, retry.Error ?? $"HTTP {retryCode} indirme başarısız.", isTransient, (int)sw.ElapsedMilliseconds);
                    }

                    return await StreamBodyAndVerifyAsync(freshResp, retry.FinalUrl, false, 0, partPath, metaPath, projectDir, request, sw, onProgress, attemptTimeoutCts.Token);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var isTransient = statusCode == 429 || statusCode >= 500 || statusCode == 408;
                    return Fail(finalUrl, statusCode, $"HTTP {statusCode} {response.ReasonPhrase}".Trim(), isTransient, (int)sw.ElapsedMilliseconds);
                }

                var rangeFrom = response.Content.Headers.ContentRange?.From;
                var canResume = statusCode == (int)HttpStatusCode.PartialContent &&
                                existingBytes > 0 &&
                                (!rangeFrom.HasValue || rangeFrom.Value == existingBytes);

                return await StreamBodyAndVerifyAsync(
                    response,
                    finalUrl,
                    canResume,
                    canResume ? existingBytes : 0,
                    partPath,
                    metaPath,
                    projectDir,
                    request,
                    sw,
                    onProgress,
                    attemptTimeoutCts.Token);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail(request.Uri.AbsoluteUri, null, $"İndirme zaman aşımına uğradı ({request.TimeoutSeconds} sn). Kısmi dosya korundu; kaldığı yerden devam edilebilir.", true, (int)sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            return Fail(request.Uri.AbsoluteUri, ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : null, ex.Message, true, (int)sw.ElapsedMilliseconds);
        }
        catch (IOException ex)
        {
            return Fail(request.Uri.AbsoluteUri, null, ex.Message, true, (int)sw.ElapsedMilliseconds);
        }
    }

    private async Task<StreamingDownloadResult> StreamBodyAndVerifyAsync(
        HttpResponseMessage response,
        string finalUrl,
        bool isResumed,
        long startOffset,
        string partPath,
        string metaPath,
        string projectDir,
        StreamingDownloadRequest request,
        Stopwatch sw,
        Func<long, long?, Task>? onProgress,
        CancellationToken attemptCt)
    {
        var statusCode = (int)response.StatusCode;
        var contentType = response.Content.Headers.ContentType?.MediaType;
        var eTag = response.Headers.ETag?.Tag;

        long? totalBytes = response.Content.Headers.ContentRange?.Length
                           ?? (isResumed && response.Content.Headers.ContentLength.HasValue
                               ? startOffset + response.Content.Headers.ContentLength.Value
                               : response.Content.Headers.ContentLength)
                           ?? request.ExpectedSizeBytes;

        if (totalBytes.HasValue && totalBytes.Value > request.MaxBytes)
        {
            return Fail(finalUrl, statusCode, $"Dosya boyutu ({totalBytes.Value:N0} byte) izin verilen maksimum limiti ({request.MaxBytes:N0} byte) aşıyor.", false, (int)sw.ElapsedMilliseconds);
        }

        // Guarantee target directory exists immediately before writing .meta / .part
        Directory.CreateDirectory(projectDir);
        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(new PartMeta(eTag, totalBytes)), attemptCt);

        var readIdleTimeout = TimeSpan.FromSeconds(Math.Clamp(request.ReadIdleTimeoutSeconds, 10, 600));

        await using (var remoteStream = await response.Content.ReadAsStreamAsync(attemptCt))
        await using (var fileStream = new FileStream(
            partPath,
            isResumed ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            BufferSize,
            useAsync: true))
        {
            if (isResumed)
            {
                fileStream.Seek(startOffset, SeekOrigin.Begin);
                fileStream.SetLength(startOffset);
            }

            var buffer = new byte[BufferSize];
            var downloaded = startOffset;
            var lastNotifyTick = Environment.TickCount64;

            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCt);
                readCts.CancelAfter(readIdleTimeout);

                var read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token);
                if (read == 0)
                    break;

                downloaded += read;
                if (downloaded > request.MaxBytes)
                {
                    return Fail(finalUrl, statusCode, $"İndirilen veri izin verilen maksimum limiti ({request.MaxBytes:N0} byte) aştı.", false, (int)sw.ElapsedMilliseconds);
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), attemptCt);

                var nowTick = Environment.TickCount64;
                if (onProgress is not null && nowTick - lastNotifyTick >= 500)
                {
                    lastNotifyTick = nowTick;
                    await onProgress(downloaded, totalBytes);
                }
            }

            await fileStream.FlushAsync(attemptCt);
            if (onProgress is not null)
                await onProgress(downloaded, totalBytes);
        }

        if (!File.Exists(partPath))
        {
            return Fail(finalUrl, statusCode, "Geçici indirme (.part) dosyası doğrulanırken bulunamadı.", true, (int)sw.ElapsedMilliseconds);
        }

        var finalInfo = new FileInfo(partPath);
        if (response.Content.Headers.ContentRange?.Length is long expectedLen && finalInfo.Length != expectedLen)
        {
            return Fail(finalUrl, statusCode, $"Eksik indirme tespit edildi: beklenen {expectedLen:N0} byte, alınan {finalInfo.Length:N0} byte.", true, (int)sw.ElapsedMilliseconds);
        }
        if (!isResumed && response.Content.Headers.ContentLength is long contentLen &&
            response.Content.Headers.ContentEncoding.Count == 0 &&
            finalInfo.Length != contentLen)
        {
            return Fail(finalUrl, statusCode, $"Dosya bütünlüğü hatası: beklenen {contentLen:N0} byte, alınan {finalInfo.Length:N0} byte.", true, (int)sw.ElapsedMilliseconds);
        }
        if (finalInfo.Length == 0)
        {
            return Fail(finalUrl, statusCode, "İndirilen dosya boş (0 byte).", false, (int)sw.ElapsedMilliseconds);
        }

        // Compute incremental SHA-256 (and optional MD5 when Zenodo provides md5:...) without loading file into RAM
        string sha256Hex;
        string? md5Hex = null;
        var needMd5 = !string.IsNullOrWhiteSpace(request.ExpectedChecksum) &&
                      request.ExpectedChecksum.StartsWith("md5:", StringComparison.OrdinalIgnoreCase);

        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var md5 = needMd5 ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null)
        await using (var verifyStream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true))
        {
            var buf = new byte[BufferSize];
            int n;
            while ((n = await verifyStream.ReadAsync(buf.AsMemory(0, buf.Length), attemptCt)) > 0)
            {
                sha.AppendData(buf, 0, n);
                md5?.AppendData(buf, 0, n);
            }
            sha256Hex = Convert.ToHexStringLower(sha.GetHashAndReset());
            if (md5 is not null)
                md5Hex = Convert.ToHexStringLower(md5.GetHashAndReset());
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectedChecksum))
        {
            var chk = request.ExpectedChecksum.Trim();
            if (chk.StartsWith("md5:", StringComparison.OrdinalIgnoreCase) && md5Hex is not null)
            {
                var expectedMd5 = chk[4..];
                if (!string.Equals(md5Hex, expectedMd5, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(partPath);
                    TryDelete(metaPath);
                    return Fail(finalUrl, statusCode, $"MD5 bütünlük doğrulaması başarısız (beklenen {expectedMd5}, hesaplanan {md5Hex}).", true, (int)sw.ElapsedMilliseconds);
                }
            }
            else if (chk.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                var expectedSha = chk[7..];
                if (!string.Equals(sha256Hex, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(partPath);
                    TryDelete(metaPath);
                    return Fail(finalUrl, statusCode, $"SHA-256 bütünlük doğrulaması başarısız (beklenen {expectedSha}, hesaplanan {sha256Hex}).", true, (int)sw.ElapsedMilliseconds);
                }
            }
        }

        var safeName = SanitizeFileName(
            request.OriginalFileName
            ?? response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName
            ?? TryExtractFileName(finalUrl)
            ?? "dataset.bin");

        Directory.CreateDirectory(projectDir);
        var destFileName = $"{request.FetchId:N}_{safeName}";
        var destFullPath = Path.Combine(projectDir, destFileName);
        File.Move(partPath, destFullPath, overwrite: true);
        TryDelete(metaPath);

        if (!File.Exists(destFullPath))
        {
            return Fail(finalUrl, statusCode, "Dosya nihai konumuna taşınamadı.", true, (int)sw.ElapsedMilliseconds);
        }

        var relPath = $"{StorageCategories.Raw}/{request.ProjectId:N}/{destFileName}";
        return new StreamingDownloadResult(
            Success: true,
            StatusCode: statusCode,
            ContentType: contentType,
            FinalUrl: finalUrl,
            StoragePath: relPath,
            FileName: safeName,
            ByteSize: finalInfo.Length,
            BytesDownloaded: finalInfo.Length,
            TotalBytes: totalBytes ?? finalInfo.Length,
            Sha256: sha256Hex,
            ETag: eTag,
            DurationMs: (int)sw.ElapsedMilliseconds,
            Resumed: isResumed,
            IsTransient: false,
            Error: null);
    }

    private static async Task<(HttpResponseMessage? Response, string FinalUrl, string? Error)> SendWithSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        long resumeFrom,
        string? ifRangeETag,
        string? kaggleCredential,
        string userAgent,
        CancellationToken ct)
    {
        var current = initialUri;
        for (var hop = 0; hop < 10; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.UserAgent.Clear();
            req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? "DatasetStudio/1.0" : userAgent);

            // Attach Kaggle Authorization ONLY on kaggle.com hosts (never forward to GCS signed URLs!)
            if (!string.IsNullOrWhiteSpace(kaggleCredential) &&
                current.Host.EndsWith("kaggle.com", StringComparison.OrdinalIgnoreCase))
            {
                KaggleDatasetProvider.ApplyAuthHeader(req, kaggleCredential);
            }

            if (resumeFrom > 0)
            {
                req.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                if (!string.IsNullOrWhiteSpace(ifRangeETag))
                    req.Headers.TryAddWithoutValidation("If-Range", ifRangeETag);
            }

            var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is Uri loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                resp.Dispose();
                current = next;
                continue;
            }

            return (resp, current.AbsoluteUri, null);
        }

        return (null, current.AbsoluteUri, "Çok fazla yönlendirme (redirect) algılandı.");
    }

    private static string SanitizeFileName(string name)
    {
        var cleaned = name.Trim().Trim('"');
        cleaned = Path.GetFileName(cleaned);
        if (string.IsNullOrWhiteSpace(cleaned))
            return "dataset.bin";
        cleaned = UnsafeFileNameChars().Replace(cleaned, "_");
        return cleaned.Length > 120 ? cleaned[^120..] : cleaned;
    }

    private static string? TryExtractFileName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        var name = Path.GetFileName(uri.AbsolutePath);
        return string.IsNullOrWhiteSpace(name) ? null : Uri.UnescapeDataString(name);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static StreamingDownloadResult Fail(string url, int? status, string error, bool transient, int durationMs)
        => new(false, status, null, url, null, null, 0, 0, null, null, null, durationMs, false, transient, error);

    private sealed record PartMeta(string? ETag, long? TotalBytes);
}
