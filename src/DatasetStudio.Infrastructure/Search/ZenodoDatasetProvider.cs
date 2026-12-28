using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class ZenodoDatasetProvider : IDatasetCatalogProvider
{
    public const string HttpClientName = "DatasetStudio.Zenodo";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ZenodoDatasetProvider> _logger;

    public DiscoveryMethod Platform => DiscoveryMethod.Zenodo;

    public ZenodoDatasetProvider(IHttpClientFactory httpClientFactory, ILogger<ZenodoDatasetProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<DatasetCandidateInfo>> SearchCatalogAsync(
        IReadOnlyList<string> queries,
        int maxResults,
        Guid userId,
        CancellationToken ct = default)
    {
        var results = new List<DatasetCandidateInfo>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var client = _httpClientFactory.CreateClient(HttpClientName);

        foreach (var q in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(2))
        {
            if (results.Count >= maxResults || ct.IsCancellationRequested) break;
            try
            {
                var url = $"https://zenodo.org/api/records?q={Uri.EscapeDataString(q.Trim())}&type=dataset&size={Math.Clamp(maxResults, 2, 8)}";
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("hits", out var hitsObj) ||
                    !hitsObj.TryGetProperty("hits", out var hits) ||
                    hits.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var rec in hits.EnumerateArray())
                {
                    if (results.Count >= maxResults) break;

                    var idStr = rec.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
                    if (string.IsNullOrWhiteSpace(idStr) || !seenIds.Add(idStr)) continue;

                    if (!rec.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                        continue;

                    var title = meta.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? $"Zenodo {idStr}" : $"Zenodo {idStr}";
                    var desc = meta.TryGetProperty("description", out var dEl) ? CatalogHeaderProbe.StripHtml(dEl.GetString(), 4000) : null;
                    var accessRight = meta.TryGetProperty("access_right", out var arEl) ? arEl.GetString() : "open";
                    var requiresAuth = !string.Equals(accessRight, "open", StringComparison.OrdinalIgnoreCase);

                    string? license = null;
                    if (meta.TryGetProperty("license", out var licObj) && licObj.ValueKind == JsonValueKind.Object &&
                        licObj.TryGetProperty("id", out var lid))
                    {
                        license = lid.GetString();
                    }

                    var tags = new List<string>();
                    if (meta.TryGetProperty("keywords", out var kwEl) && kwEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var kw in kwEl.EnumerateArray())
                        {
                            var ks = kw.GetString();
                            if (!string.IsNullOrWhiteSpace(ks)) tags.Add(ks);
                        }
                    }

                    var files = new List<DatasetCandidateFile>();
                    if (rec.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in filesEl.EnumerateArray())
                        {
                            var key = f.TryGetProperty("key", out var kEl) ? kEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(key)) continue;
                            var fmt = CatalogHeaderProbe.InferFormatFromPath(key);
                            if (fmt is not (DocumentKind.Parquet or DocumentKind.Csv or DocumentKind.Jsonl or DocumentKind.Json or DocumentKind.Xlsx or DocumentKind.Zip))
                                continue;

                            var dlUrl = f.TryGetProperty("links", out var lkObj) && lkObj.TryGetProperty("self", out var sUrl)
                                ? sUrl.GetString()
                                : null;
                            if (string.IsNullOrWhiteSpace(dlUrl)) continue;

                            var size = f.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sz) && sz > 0 ? sz : (long?)null;
                            var checksum = f.TryGetProperty("checksum", out var csEl) ? csEl.GetString() : null;

                            files.Add(new DatasetCandidateFile(
                                Path: key,
                                DownloadUrl: dlUrl,
                                Format: fmt,
                                Split: CatalogHeaderProbe.InferSplitFromPath(key),
                                SizeBytes: size,
                                Checksum: checksum));
                        }
                    }

                    if (files.Count == 0) continue;

                    var pageUrl = rec.TryGetProperty("links", out var recLinks) && recLinks.TryGetProperty("self_html", out var sh)
                        ? sh.GetString() ?? $"https://zenodo.org/records/{idStr}"
                        : $"https://zenodo.org/records/{idStr}";

                    var primaryTabular = files.FirstOrDefault(f => f.Format is DocumentKind.Csv or DocumentKind.Jsonl) ?? files[0];
                    var (cols, sampleRows) = !requiresAuth
                        ? await CatalogHeaderProbe.ProbeTabularUrlAsync(client, primaryTabular.DownloadUrl, primaryTabular.Format, ct)
                        : ([], []);

                    var totalBytes = files.Sum(f => f.SizeBytes ?? 0);
                    var modality = CatalogHeaderProbe.InferModality(tags, files.Select(f => f.Path), cols);

                    results.Add(new DatasetCandidateInfo(
                        CanonicalKey: DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.Zenodo, idStr, pageUrl),
                        Platform: DiscoveryMethod.Zenodo,
                        ExternalId: idStr,
                        Title: title,
                        DatasetPageUrl: pageUrl,
                        PrimaryDownloadUrl: primaryTabular.DownloadUrl,
                        Description: desc,
                        Modality: modality,
                        PrimaryFormat: primaryTabular.Format,
                        TotalSizeBytes: totalBytes > 0 ? totalBytes : null,
                        EstimatedRowCount: null,
                        Columns: cols,
                        Files: files,
                        Tags: tags.Take(15).ToList(),
                        SampleRows: sampleRows,
                        License: license,
                        RequiresAuth: requiresAuth,
                        PopularityHint: 0.65));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogDebug(ex, "Zenodo search failed for '{Query}'.", q); }
        }

        return results;
    }
}
