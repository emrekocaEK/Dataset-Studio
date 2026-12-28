using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class HuggingFaceDatasetProvider : IDatasetCatalogProvider
{
    public const string HttpClientName = "DatasetStudio.HuggingFace";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<HuggingFaceDatasetProvider> _logger;

    public DiscoveryMethod Platform => DiscoveryMethod.HuggingFace;

    public HuggingFaceDatasetProvider(IHttpClientFactory httpClientFactory, ILogger<HuggingFaceDatasetProvider> logger)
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
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawCandidates = new List<(string Id, int Downloads, int Likes, string? Desc, List<string> Tags, string? License)>();
        var client = _httpClientFactory.CreateClient(HttpClientName);

        foreach (var rawQuery in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(4))
        {
            if (ct.IsCancellationRequested)
                break;

            try
            {
                var url = $"https://huggingface.co/api/datasets?search={Uri.EscapeDataString(rawQuery.Trim())}&sort=downloads&direction=-1&limit=10&full=true";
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
                    if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                        continue;

                    if (item.TryGetProperty("private", out var privEl) && privEl.ValueKind == JsonValueKind.True)
                        continue;
                    if (item.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True)
                        continue;
                    if (item.TryGetProperty("gated", out var gatedEl) &&
                        (gatedEl.ValueKind == JsonValueKind.True ||
                         (gatedEl.ValueKind == JsonValueKind.String && !string.Equals(gatedEl.GetString(), "false", StringComparison.OrdinalIgnoreCase))))
                    {
                        continue;
                    }

                    var downloads = item.TryGetProperty("downloads", out var dlEl) && dlEl.TryGetInt32(out var dl) ? dl : 0;
                    var likes = item.TryGetProperty("likes", out var lkEl) && lkEl.TryGetInt32(out var lk) ? lk : 0;
                    var desc = item.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String
                        ? descEl.GetString()
                        : null;

                    var tags = new List<string>();
                    string? license = null;
                    if (item.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in tagsEl.EnumerateArray())
                        {
                            var ts = t.GetString();
                            if (string.IsNullOrWhiteSpace(ts)) continue;
                            if (ts.StartsWith("license:", StringComparison.OrdinalIgnoreCase))
                                license ??= ts[8..];
                            else
                                tags.Add(ts);
                        }
                    }

                    if (license is null && item.TryGetProperty("cardData", out var cardEl) && cardEl.ValueKind == JsonValueKind.Object)
                    {
                        if (cardEl.TryGetProperty("license", out var licEl) && licEl.ValueKind == JsonValueKind.String)
                            license = licEl.GetString();
                    }

                    rawCandidates.Add((id, downloads, likes, desc, tags, license));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Hugging Face catalog search failed for query '{Query}'.", rawQuery);
            }
        }

        var top = rawCandidates
            .OrderByDescending(c => c.Downloads)
            .ThenByDescending(c => c.Likes)
            .Take(Math.Max(6, maxResults * 2))
            .ToList();

        using var throttle = new SemaphoreSlim(4, 4);
        var tasks = top.Select(async c =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                return await InspectDatasetAsync(client, c.Id, c.Downloads, c.Likes, c.Desc, c.Tags, c.License, ct);
            }
            finally
            {
                throttle.Release();
            }
        });

        var inspected = await Task.WhenAll(tasks);
        return inspected
            .Where(x => x is not null)
            .Select(x => x!)
            .Take(maxResults)
            .ToList();
    }

    public async Task<IReadOnlyList<SearchHit>> SearchDatasetsAsync(
        IReadOnlyList<string> queries,
        int maxResults,
        CancellationToken ct = default)
    {
        var catalog = await SearchCatalogAsync(queries, maxResults, Guid.Empty, ct);
        var hits = new List<SearchHit>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in catalog)
        {
            var url = item.PrimaryDownloadUrl ?? item.Files.FirstOrDefault()?.DownloadUrl;
            if (string.IsNullOrWhiteSpace(url) || !seenUrls.Add(url))
                continue;

            var snippet = !string.IsNullOrWhiteSpace(item.Description)
                ? Truncate(item.Description.Replace('\n', ' '), 180)
                : $"Hugging Face açık veri seti ({item.PrimaryFormat}, {item.EstimatedRowCount?.ToString("N0") ?? "?"} kayıt)";

            hits.Add(new SearchHit(
                url,
                item.Title,
                snippet,
                Math.Clamp(0.70 + item.PopularityHint * 0.29, 0.70, 0.99),
                ProviderKind.Gemini,
                DiscoveryMethod.HuggingFace));
        }

        return hits;
    }

    public async Task<IReadOnlyList<DatasetCandidateFile>> ResolveFullFilesAsync(string datasetId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(datasetId))
            return [];

        var client = _httpClientFactory.CreateClient(HttpClientName);
        var (files, _, _) = await InspectFilesAndSizeAsync(client, datasetId.Trim(), ct);
        return files;
    }

    public async Task<string?> TryResolveDatasetUrlAsync(string datasetId, CancellationToken ct = default)
    {
        var files = await ResolveFullFilesAsync(datasetId, ct);
        var train = files.FirstOrDefault(f => string.Equals(f.Split, "train", StringComparison.OrdinalIgnoreCase));
        return (train ?? files.FirstOrDefault())?.DownloadUrl;
    }

    public async Task<DatasetPreviewDto> FetchPreviewAsync(
        Guid candidateId,
        string datasetId,
        string title,
        string? description,
        IReadOnlyList<DatasetCandidateFile> files,
        long? totalEstimatedRows,
        int maxRows,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(maxRows <= 0 ? 100 : maxRows, 1, 100);
        var client = _httpClientFactory.CreateClient(HttpClientName);
        var encoded = Uri.EscapeDataString(datasetId.Trim());

        try
        {
            using var spResp = await client.GetAsync($"https://datasets-server.huggingface.co/splits?dataset={encoded}", ct);
            if (spResp.IsSuccessStatusCode)
            {
                var spJson = await spResp.Content.ReadAsStringAsync(ct);
                using var spDoc = JsonDocument.Parse(spJson);
                if (spDoc.RootElement.TryGetProperty("splits", out var splits) &&
                    splits.ValueKind == JsonValueKind.Array &&
                    splits.GetArrayLength() > 0)
                {
                    var chosen = splits[0];
                    foreach (var sp in splits.EnumerateArray())
                    {
                        if (sp.TryGetProperty("split", out var sn) && string.Equals(sn.GetString(), "train", StringComparison.OrdinalIgnoreCase))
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
                        var rowsUrl = $"https://datasets-server.huggingface.co/rows?dataset={Uri.EscapeDataString(ds)}&config={Uri.EscapeDataString(cfg)}&split={Uri.EscapeDataString(split)}&offset=0&length={clamped}";
                        using var rResp = await client.GetAsync(rowsUrl, ct);
                        if (rResp.IsSuccessStatusCode)
                        {
                            var rJson = await rResp.Content.ReadAsStringAsync(ct);
                            var (cols, rows) = ParseHfRowsPayload(rJson, clamped);
                            if (rows.Count > 0)
                            {
                                return new DatasetPreviewDto(
                                    candidateId,
                                    title,
                                    IsPreviewOnly: true,
                                    PreviewRowCount: rows.Count,
                                    TotalEstimatedRows: totalEstimatedRows,
                                    Columns: cols,
                                    Rows: rows,
                                    Files: files,
                                    ReadmeExcerpt: description);
                            }
                        }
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
            _logger.LogDebug(ex, "HF preview rows fetch failed for '{DatasetId}'.", datasetId);
        }

        // Fallback: range-probe CSV/JSONL direct file
        var tabular = files.FirstOrDefault(f => f.Format is DocumentKind.Csv or DocumentKind.Jsonl);
        if (tabular is not null)
        {
            var (cols, sample) = await CatalogHeaderProbe.ProbeTabularUrlAsync(client, tabular.DownloadUrl, tabular.Format, ct);
            return new DatasetPreviewDto(
                candidateId,
                title,
                IsPreviewOnly: true,
                PreviewRowCount: sample.Count,
                TotalEstimatedRows: totalEstimatedRows,
                Columns: cols,
                Rows: sample,
                Files: files,
                ReadmeExcerpt: description);
        }

        return new DatasetPreviewDto(
            candidateId,
            title,
            IsPreviewOnly: true,
            PreviewRowCount: 0,
            TotalEstimatedRows: totalEstimatedRows,
            Columns: [],
            Rows: [],
            Files: files,
            ReadmeExcerpt: description,
            Message: "Bu veri seti için hızlı önizleme alınamadı; dosyaları doğrudan indirebilirsiniz.");
    }

    private async Task<DatasetCandidateInfo?> InspectDatasetAsync(
        HttpClient client,
        string datasetId,
        int downloads,
        int likes,
        string? listDesc,
        List<string> tags,
        string? license,
        CancellationToken ct)
    {
        var (files, totalRows, totalSizeBytes) = await InspectFilesAndSizeAsync(client, datasetId, ct);

        // Fetch columns + up to 5 sample rows strictly for relevance evaluation (NEVER added to Files!)
        var (columns, sampleRows) = await FetchSchemaAndSampleAsync(client, datasetId, files, ct);

        var primaryFormat = files.Count > 0
            ? files.OrderByDescending(f => f.Format == DocumentKind.Parquet ? 2 : 1).First().Format
            : DocumentKind.Unknown;

        var modality = CatalogHeaderProbe.InferModality(tags, files.Select(f => f.Path), columns);
        var cleanDesc = !string.IsNullOrWhiteSpace(listDesc) ? CatalogHeaderProbe.StripHtml(listDesc, 4000) : null;
        var popularity = downloads > 0 ? Math.Min(1.0, Math.Log10(downloads + 1) / 5.0) : 0.0;

        return new DatasetCandidateInfo(
            CanonicalKey: DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.HuggingFace, datasetId, $"https://huggingface.co/datasets/{datasetId}"),
            Platform: DiscoveryMethod.HuggingFace,
            ExternalId: datasetId,
            Title: datasetId,
            DatasetPageUrl: $"https://huggingface.co/datasets/{datasetId}",
            PrimaryDownloadUrl: files.FirstOrDefault()?.DownloadUrl,
            Description: cleanDesc,
            Modality: modality,
            PrimaryFormat: primaryFormat,
            TotalSizeBytes: totalSizeBytes,
            EstimatedRowCount: totalRows,
            Columns: columns,
            Files: files,
            Tags: tags.Take(15).ToList(),
            SampleRows: sampleRows,
            License: license,
            RequiresAuth: false,
            PopularityHint: popularity);
    }

    private async Task<(List<DatasetCandidateFile> Files, long? TotalRows, long? TotalSizeBytes)> InspectFilesAndSizeAsync(
        HttpClient client,
        string datasetId,
        CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(datasetId);
        long? totalRows = null;
        long? totalBytesFromSize = null;
        var splitRows = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        // 1. /size endpoint for exact row counts and byte sizes across all splits
        try
        {
            using var szResp = await client.GetAsync($"https://datasets-server.huggingface.co/size?dataset={encoded}", ct);
            if (szResp.IsSuccessStatusCode)
            {
                var json = await szResp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("size", out var sz))
                {
                    if (sz.TryGetProperty("dataset", out var ds))
                    {
                        if (ds.TryGetProperty("num_rows", out var nr) && nr.TryGetInt64(out var n) && n > 0)
                            totalRows = n;
                        if (ds.TryGetProperty("num_bytes_parquet_files", out var nb) && nb.TryGetInt64(out var b) && b > 0)
                            totalBytesFromSize = b;
                    }
                    if (sz.TryGetProperty("splits", out var splits) && splits.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var sp in splits.EnumerateArray())
                        {
                            var name = sp.TryGetProperty("split", out var sn) ? sn.GetString() : null;
                            var rows = sp.TryGetProperty("num_rows", out var rn) && rn.TryGetInt64(out var r) ? r : 0;
                            if (!string.IsNullOrWhiteSpace(name) && rows > 0)
                                splitRows[name] = splitRows.GetValueOrDefault(name) + rows;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogDebug(ex, "HF size lookup failed for '{DatasetId}'.", datasetId); }

        // 2. /parquet endpoint — ALL shards, NO 25 MB cap, NEVER /rows!
        var parquetFiles = new List<DatasetCandidateFile>();
        try
        {
            using var pqResp = await client.GetAsync($"https://datasets-server.huggingface.co/parquet?dataset={encoded}", ct);
            if (pqResp.IsSuccessStatusCode)
            {
                var json = await pqResp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("parquet_files", out var pf) && pf.ValueKind == JsonValueKind.Array)
                {
                    var shardCountsBySplit = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var rawShards = new List<(string Config, string Split, string Filename, string Url, long? Size)>();

                    foreach (var f in pf.EnumerateArray())
                    {
                        var fileUrl = f.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(fileUrl)) continue;
                        var size = f.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) && s > 0 ? s : (long?)null;
                        var split = f.TryGetProperty("split", out var spEl) ? spEl.GetString() : null;
                        var cfg = f.TryGetProperty("config", out var cEl) ? cEl.GetString() ?? "default" : "default";
                        var fname = f.TryGetProperty("filename", out var fnEl) ? fnEl.GetString() ?? Path.GetFileName(fileUrl) : Path.GetFileName(fileUrl);
                        rawShards.Add((cfg, split ?? "train", fname, fileUrl, size));
                        shardCountsBySplit[split ?? "train"] = shardCountsBySplit.GetValueOrDefault(split ?? "train") + 1;
                    }

                    foreach (var sh in rawShards)
                    {
                        long? est = null;
                        if (shardCountsBySplit.TryGetValue(sh.Split, out var sc) && sc == 1 && splitRows.TryGetValue(sh.Split, out var sr))
                            est = sr;

                        parquetFiles.Add(new DatasetCandidateFile(
                            Path: $"{sh.Config}/{sh.Split}/{sh.Filename}",
                            DownloadUrl: sh.Url,
                            Format: DocumentKind.Parquet,
                            Split: sh.Split,
                            SizeBytes: sh.Size,
                            Checksum: null,
                            EstimatedRows: est));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogDebug(ex, "HF parquet lookup failed for '{DatasetId}'.", datasetId); }

        if (parquetFiles.Count > 0)
        {
            var sumSize = parquetFiles.Sum(f => f.SizeBytes ?? 0);
            return (parquetFiles, totalRows, sumSize > 0 ? sumSize : totalBytesFromSize);
        }

        // 3. Original repository files via /tree/main?recursive=true (NEVER datasets-server /rows!)
        var repoFiles = new List<DatasetCandidateFile>();
        try
        {
            using var treeResp = await client.GetAsync($"https://huggingface.co/api/datasets/{datasetId}/tree/main?recursive=true", ct);
            if (treeResp.IsSuccessStatusCode)
            {
                var json = await treeResp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var node in doc.RootElement.EnumerateArray())
                    {
                        var type = node.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                        if (!string.Equals(type, "file", StringComparison.OrdinalIgnoreCase)) continue;
                        var path = node.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(path)) continue;

                        var fmt = CatalogHeaderProbe.InferFormatFromPath(path);
                        if (fmt is not (DocumentKind.Parquet or DocumentKind.Csv or DocumentKind.Jsonl or DocumentKind.Json or DocumentKind.Xlsx or DocumentKind.Zip))
                            continue;

                        var size = node.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) && s > 0 ? s : (long?)null;
                        var oid = node.TryGetProperty("oid", out var oEl) ? oEl.GetString() : null;
                        var escapedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
                        var dlUrl = $"https://huggingface.co/datasets/{datasetId}/resolve/main/{escapedPath}";

                        repoFiles.Add(new DatasetCandidateFile(
                            Path: path,
                            DownloadUrl: dlUrl,
                            Format: fmt,
                            Split: CatalogHeaderProbe.InferSplitFromPath(path),
                            SizeBytes: size,
                            Checksum: oid,
                            EstimatedRows: null));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _logger.LogDebug(ex, "HF tree lookup failed for '{DatasetId}'.", datasetId); }

        var totalRepoBytes = repoFiles.Sum(f => f.SizeBytes ?? 0);
        return (repoFiles, totalRows, totalRepoBytes > 0 ? totalRepoBytes : totalBytesFromSize);
    }

    private async Task<(List<ColumnDefinition> Columns, List<Dictionary<string, string?>> SampleRows)> FetchSchemaAndSampleAsync(
        HttpClient client,
        string datasetId,
        List<DatasetCandidateFile> files,
        CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(datasetId);
        try
        {
            var split = files.FirstOrDefault(f => string.Equals(f.Split, "train", StringComparison.OrdinalIgnoreCase))?.Split
                        ?? files.FirstOrDefault()?.Split
                        ?? "train";
            var config = "default";
            if (files.Count > 0 && files[0].Path.Contains('/', StringComparison.Ordinal) && files[0].Format == DocumentKind.Parquet)
            {
                var parts = files[0].Path.Split('/');
                if (parts.Length >= 3)
                    config = parts[0];
            }

            var url = $"https://datasets-server.huggingface.co/first-rows?dataset={encoded}&config={Uri.EscapeDataString(config)}&split={Uri.EscapeDataString(split)}";
            using var resp = await client.GetAsync(url, ct);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                var (cols, rows) = ParseHfRowsPayload(json, 5);
                if (cols.Count > 0)
                    return (cols, rows);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* Fallback to CSV/JSONL probe below */ }

        var direct = files.FirstOrDefault(f => f.Format is DocumentKind.Csv or DocumentKind.Jsonl);
        if (direct is not null)
            return await CatalogHeaderProbe.ProbeTabularUrlAsync(client, direct.DownloadUrl, direct.Format, ct);

        return ([], []);
    }

    private static (List<ColumnDefinition> Columns, List<Dictionary<string, string?>> Rows) ParseHfRowsPayload(string json, int maxRows)
    {
        var cols = new List<ColumnDefinition>();
        var rows = new List<Dictionary<string, string?>>();
        using var doc = JsonDocument.Parse(json);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawToSafe = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (doc.RootElement.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in features.EnumerateArray())
            {
                if (cols.Count >= 100) break;
                var name = f.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var dtype = string.Empty;
                if (f.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.Object &&
                    tEl.TryGetProperty("dtype", out var dtEl))
                {
                    dtype = dtEl.GetString() ?? string.Empty;
                }

                var safeName = ColumnNameSanitizer.ToIdentifier(name, usedNames);
                rawToSafe[name] = safeName;
                cols.Add(new ColumnDefinition
                {
                    Name = safeName,
                    DisplayName = ColumnNameSanitizer.ToDisplayName(name, safeName),
                    DataType = CatalogHeaderProbe.MapHfDtype(dtype)
                });
            }
        }

        if (doc.RootElement.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rowsEl.EnumerateArray())
            {
                if (rows.Count >= maxRows) break;
                if (!item.TryGetProperty("row", out var rowObj) || rowObj.ValueKind != JsonValueKind.Object) continue;

                var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var prop in rowObj.EnumerateObject())
                {
                    if (!rawToSafe.TryGetValue(prop.Name, out var safe))
                    {
                        if (cols.Count >= 100) continue;
                        safe = ColumnNameSanitizer.ToIdentifier(prop.Name, usedNames);
                        rawToSafe[prop.Name] = safe;
                        cols.Add(new ColumnDefinition
                        {
                            Name = safe,
                            DisplayName = ColumnNameSanitizer.ToDisplayName(prop.Name, safe),
                            DataType = ColumnDataType.Text
                        });
                    }

                    dict[safe] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        JsonValueKind.String => prop.Value.GetString(),
                        _ => prop.Value.GetRawText()
                    };
                }
                rows.Add(dict);
            }
        }

        return (cols, rows);
    }

    private static string Truncate(string value, int maxLen)
        => value.Length <= maxLen ? value : value[..maxLen].TrimEnd() + "...";
}
