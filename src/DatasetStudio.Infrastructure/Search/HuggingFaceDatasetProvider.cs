using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class HuggingFaceDatasetProvider
{
    public const string HttpClientName = "DatasetStudio.HuggingFace";
    private const long MaxParquetBytes = 25L * 1024 * 1024;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HuggingFaceDatasetProvider> _logger;

    public HuggingFaceDatasetProvider(IHttpClientFactory httpClientFactory, ILogger<HuggingFaceDatasetProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SearchHit>> SearchDatasetsAsync(
        IReadOnlyList<string> queries,
        int maxResults,
        CancellationToken ct = default)
    {
        var hits = new List<SearchHit>();
        var seenDatasetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Id, int Downloads, string? Description)>();

        var client = _httpClientFactory.CreateClient(HttpClientName);

        foreach (var rawQuery in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(4))
        {
            if (ct.IsCancellationRequested)
                break;

            try
            {
                var url = $"https://huggingface.co/api/datasets?search={Uri.EscapeDataString(rawQuery.Trim())}&sort=downloads&direction=-1&limit=8";
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                    continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id) || !seenDatasetIds.Add(id))
                        continue;

                    var downloads = item.TryGetProperty("downloads", out var dlEl) && dlEl.TryGetInt32(out var dl) ? dl : 0;
                    var desc = item.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                        ? descEl.GetString()
                        : null;

                    // Skip private/gated datasets
                    if (item.TryGetProperty("gated", out var gatedEl) &&
                        ((gatedEl.ValueKind == JsonValueKind.True) ||
                         (gatedEl.ValueKind == JsonValueKind.String && !string.Equals(gatedEl.GetString(), "false", StringComparison.OrdinalIgnoreCase))))
                    {
                        continue;
                    }

                    candidates.Add((id, downloads, desc));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Hugging Face dataset search failed for query '{Query}'.", rawQuery);
            }
        }

        // Prefer popular, well-used datasets first
        foreach (var (id, downloads, desc) in candidates.OrderByDescending(c => c.Downloads).Take(Math.Max(6, maxResults * 2)))
        {
            if (hits.Count >= maxResults)
                break;

            var resolvedUrl = await TryResolveDatasetUrlAsync(id, ct);
            if (string.IsNullOrWhiteSpace(resolvedUrl) || !seenUrls.Add(resolvedUrl))
                continue;

            var formatHint = resolvedUrl.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase) ? "Parquet" : "JSON";
            var snippet = !string.IsNullOrWhiteSpace(desc)
                ? Truncate(desc.Replace('\n', ' '), 180)
                : $"Hugging Face açık veri seti ({formatHint}, {downloads:N0} indirme)";

            hits.Add(new SearchHit(
                resolvedUrl,
                id,
                snippet,
                downloads > 0 ? Math.Min(0.99, 0.70 + Math.Log10(downloads + 1) * 0.06) : 0.70,
                ProviderKind.Gemini,
                DiscoveryMethod.HuggingFace));
        }

        return hits;
    }

    public async Task<string?> TryResolveDatasetUrlAsync(string datasetId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(datasetId))
            return null;

        var client = _httpClientFactory.CreateClient(HttpClientName);
        var encodedId = Uri.EscapeDataString(datasetId.Trim());

        // 1. Prefer direct Parquet file (<= 25 MB)
        try
        {
            using var pqResp = await client.GetAsync($"https://datasets-server.huggingface.co/parquet?dataset={encodedId}", ct);
            if (pqResp.IsSuccessStatusCode)
            {
                var json = await pqResp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("parquet_files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    string? fallbackUrl = null;
                    foreach (var f in files.EnumerateArray())
                    {
                        var fileUrl = f.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                        var size = f.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) ? s : 0;
                        var split = f.TryGetProperty("split", out var spEl) ? spEl.GetString() : null;

                        if (string.IsNullOrWhiteSpace(fileUrl) || size <= 0 || size > MaxParquetBytes)
                            continue;

                        if (string.Equals(split, "train", StringComparison.OrdinalIgnoreCase))
                            return fileUrl;

                        fallbackUrl ??= fileUrl;
                    }

                    if (fallbackUrl is not null)
                        return fallbackUrl;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hugging Face parquet lookup failed for '{DatasetId}'.", datasetId);
        }

        // 2. Fallback: datasets-server /rows API (100 rows JSON)
        try
        {
            using var spResp = await client.GetAsync($"https://datasets-server.huggingface.co/splits?dataset={encodedId}", ct);
            if (spResp.IsSuccessStatusCode)
            {
                var json = await spResp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("splits", out var splits) &&
                    splits.ValueKind == JsonValueKind.Array &&
                    splits.GetArrayLength() > 0)
                {
                    var chosen = splits[0];
                    foreach (var sp in splits.EnumerateArray())
                    {
                        var splitName = sp.TryGetProperty("split", out var sn) ? sn.GetString() : null;
                        if (string.Equals(splitName, "train", StringComparison.OrdinalIgnoreCase))
                        {
                            chosen = sp;
                            break;
                        }
                    }

                    var ds = chosen.TryGetProperty("dataset", out var dsEl) ? dsEl.GetString() : datasetId;
                    var cfg = chosen.TryGetProperty("config", out var cfgEl) ? cfgEl.GetString() : "default";
                    var split = chosen.TryGetProperty("split", out var slEl) ? slEl.GetString() : "train";

                    if (!string.IsNullOrWhiteSpace(ds) && !string.IsNullOrWhiteSpace(cfg) && !string.IsNullOrWhiteSpace(split))
                    {
                        return $"https://datasets-server.huggingface.co/rows?dataset={Uri.EscapeDataString(ds)}&config={Uri.EscapeDataString(cfg)}&split={Uri.EscapeDataString(split)}&offset=0&length=100";
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hugging Face splits lookup failed for '{DatasetId}'.", datasetId);
        }

        return null;
    }

    private static string Truncate(string value, int maxLen)
        => value.Length <= maxLen ? value : value[..maxLen].TrimEnd() + "...";
}
