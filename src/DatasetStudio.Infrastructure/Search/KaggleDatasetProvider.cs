using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class KaggleDatasetProvider : IDatasetCatalogProvider, IKaggleKeyTester
{
    public const string HttpClientName = "DatasetStudio.Kaggle";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICredentialStore _credentialStore;
    private readonly ILogger<KaggleDatasetProvider> _logger;

    public DiscoveryMethod Platform => DiscoveryMethod.Kaggle;

    public KaggleDatasetProvider(
        IHttpClientFactory httpClientFactory,
        ICredentialStore credentialStore,
        ILogger<KaggleDatasetProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credentialStore = credentialStore;
        _logger = logger;
    }

    public static void ApplyAuthHeader(HttpRequestMessage request, string? rawCredential)
    {
        if (string.IsNullOrWhiteSpace(rawCredential))
            return;

        var trimmed = rawCredential.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var u = doc.RootElement.TryGetProperty("username", out var uEl) ? uEl.GetString() : null;
                var k = doc.RootElement.TryGetProperty("key", out var kEl) ? kEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(u) && !string.IsNullOrWhiteSpace(k))
                {
                    var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{u.Trim()}:{k.Trim()}"));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", b64);
                    return;
                }
            }
            catch
            {
                // Fall through to raw formats
            }
        }

        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmed));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", b64);
            return;
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmed);
    }

    public async Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "Kaggle API anahtarı boş olamaz. 'username:key', kaggle.json içeriği veya KGAT_ token girin.");

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.kaggle.com/api/v1/datasets/list?search=iris&page=1");
            ApplyAuthHeader(req, apiKey);
            using var resp = await client.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (false, "Kaggle kimlik bilgileri geçersiz (401/403). 'username:key', kaggle.json veya KAGGLE_API_TOKEN kontrol edin.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"Kaggle API yanıtı: HTTP {(int)resp.StatusCode}");
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<DatasetCandidateInfo>> SearchCatalogAsync(
        IReadOnlyList<string> queries,
        int maxResults,
        Guid userId,
        CancellationToken ct = default)
    {
        var apiKey = userId != Guid.Empty
            ? await _credentialStore.GetKeyAsync(userId, ProviderKind.Kaggle, ct)
            : Environment.GetEnvironmentVariable("KAGGLE_API_TOKEN");

        var client = _httpClientFactory.CreateClient(HttpClientName);
        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var listItems = new List<(string Ref, string Title, string? Subtitle, string? License, long? TotalBytes, double Usability, int Votes)>();

        foreach (var q in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(3))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var url = $"https://www.kaggle.com/api/v1/datasets/list?search={Uri.EscapeDataString(q.Trim())}&sortBy=votes";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                ApplyAuthHeader(req, apiKey);
                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var dsRef = item.TryGetProperty("ref", out var rEl) ? rEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(dsRef) || !seenRefs.Add(dsRef)) continue;

                    var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? dsRef : dsRef;
                    var subtitle = item.TryGetProperty("subtitle", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
                    var license = item.TryGetProperty("licenseName", out var lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
                    var bytes = item.TryGetProperty("totalBytes", out var bEl) && bEl.TryGetInt64(out var b) && b > 0 ? b : (long?)null;
                    var usability = item.TryGetProperty("usabilityRating", out var uEl) && uEl.TryGetDouble(out var u) ? u : 0.0;
                    var votes = item.TryGetProperty("voteCount", out var vEl) && vEl.TryGetInt32(out var v) ? v : 0;

                    listItems.Add((dsRef, title, subtitle, license, bytes, usability, votes));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogDebug(ex, "Kaggle list search failed for '{Query}'.", q); }
        }

        var top = listItems
            .OrderByDescending(x => x.Usability)
            .ThenByDescending(x => x.Votes)
            .Take(Math.Max(5, maxResults))
            .ToList();

        using var throttle = new SemaphoreSlim(3, 3);
        var tasks = top.Select(async item =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                return await InspectDatasetAsync(client, item.Ref, item.Title, item.Subtitle, item.License, item.TotalBytes, item.Usability, apiKey, ct);
            }
            finally
            {
                throttle.Release();
            }
        });

        return (await Task.WhenAll(tasks)).Where(x => x is not null).Select(x => x!).ToList();
    }

    private async Task<DatasetCandidateInfo?> InspectDatasetAsync(
        HttpClient client,
        string dsRef,
        string title,
        string? subtitle,
        string? listLicense,
        long? listBytes,
        double usability,
        string? apiKey,
        CancellationToken ct)
    {
        var description = subtitle;
        var license = listLicense;
        var tags = new List<string>();
        var files = new List<DatasetCandidateFile>();
        var columns = new List<ColumnDefinition>();
        long? totalBytes = listBytes;
        var requiresAuth = false;

        // 1. Dataset metadata / README description
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.kaggle.com/api/v1/datasets/view/{dsRef}");
            ApplyAuthHeader(req, apiKey);
            using var resp = await client.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                requiresAuth = true;
            else if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                    description = CatalogHeaderProbe.StripHtml(dEl.GetString(), 4000);
                if (doc.RootElement.TryGetProperty("licenseName", out var lEl) && lEl.ValueKind == JsonValueKind.String)
                    license = lEl.GetString() ?? license;
                if (doc.RootElement.TryGetProperty("totalBytes", out var tbEl) && tbEl.TryGetInt64(out var tb) && tb > 0)
                    totalBytes = tb;
                if (doc.RootElement.TryGetProperty("keywords", out var kwEl) && kwEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var kw in kwEl.EnumerateArray())
                    {
                        var ks = kw.GetString();
                        if (!string.IsNullOrWhiteSpace(ks)) tags.Add(ks);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* best effort */ }

        // 2. Individual files & column metadata
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://www.kaggle.com/api/v1/datasets/list/{dsRef}");
            ApplyAuthHeader(req, apiKey);
            using var resp = await client.SendAsync(req, ct);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                requiresAuth = true;
            else if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("datasetFiles", out var dfEl) && dfEl.ValueKind == JsonValueKind.Array)
                {
                    var usedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in dfEl.EnumerateArray())
                    {
                        var fname = f.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(fname)) continue;
                        var fsize = f.TryGetProperty("totalBytes", out var sEl) && sEl.TryGetInt64(out var s) && s > 0 ? s : (long?)null;
                        var fmt = CatalogHeaderProbe.InferFormatFromPath(fname);
                        var dlUrl = $"https://www.kaggle.com/api/v1/datasets/download/{dsRef}/{Uri.EscapeDataString(fname)}";
                        if (fmt is DocumentKind.Csv or DocumentKind.Parquet or DocumentKind.Json or DocumentKind.Jsonl or DocumentKind.Xlsx or DocumentKind.Zip)
                        {
                            files.Add(new DatasetCandidateFile(
                                Path: fname,
                                DownloadUrl: dlUrl,
                                Format: fmt,
                                Split: CatalogHeaderProbe.InferSplitFromPath(fname),
                                SizeBytes: fsize));
                        }

                        if (f.TryGetProperty("columns", out var colsEl) && colsEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in colsEl.EnumerateArray())
                            {
                                if (columns.Count >= 100) break;
                                var cname = c.TryGetProperty("name", out var cnEl) ? cnEl.GetString() : null;
                                if (string.IsNullOrWhiteSpace(cname)) continue;
                                var safe = ColumnNameSanitizer.ToIdentifier(cname, usedCols);
                                columns.Add(new ColumnDefinition
                                {
                                    Name = safe,
                                    DisplayName = ColumnNameSanitizer.ToDisplayName(cname, safe),
                                    DataType = ColumnDataType.Text
                                });
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* best effort */ }

        // Always provide full ZIP archive download URL from official Kaggle API if no individual file listed
        var bundleUrl = $"https://www.kaggle.com/api/v1/datasets/download/{dsRef}";
        if (files.Count == 0)
        {
            files.Add(new DatasetCandidateFile(
                Path: $"{dsRef.Replace('/', '_')}.zip",
                DownloadUrl: bundleUrl,
                Format: DocumentKind.Zip,
                Split: null,
                SizeBytes: totalBytes));
        }

        // Check if anonymous download is allowed when no Kaggle key is configured (only metadata-based if 401/403)
        var primaryFormat = files.Count > 0 ? files[0].Format : DocumentKind.Zip;
        var modality = CatalogHeaderProbe.InferModality(tags, files.Select(f => f.Path), columns);

        return new DatasetCandidateInfo(
            CanonicalKey: DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.Kaggle, dsRef, $"https://www.kaggle.com/datasets/{dsRef}"),
            Platform: DiscoveryMethod.Kaggle,
            ExternalId: dsRef,
            Title: title,
            DatasetPageUrl: $"https://www.kaggle.com/datasets/{dsRef}",
            PrimaryDownloadUrl: bundleUrl,
            Description: description,
            Modality: modality,
            PrimaryFormat: primaryFormat,
            TotalSizeBytes: totalBytes ?? files.Sum(f => f.SizeBytes ?? 0),
            EstimatedRowCount: null,
            Columns: columns,
            Files: files,
            Tags: tags.Take(15).ToList(),
            SampleRows: [],
            License: license,
            RequiresAuth: requiresAuth,
            PopularityHint: Math.Clamp(usability, 0.0, 1.0));
    }
}
