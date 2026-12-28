using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class UciDatasetProvider : IDatasetCatalogProvider
{
    public const string HttpClientName = "DatasetStudio.Uci";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UciDatasetProvider> _logger;

    public DiscoveryMethod Platform => DiscoveryMethod.Uci;

    public UciDatasetProvider(IHttpClientFactory httpClientFactory, ILogger<UciDatasetProvider> logger)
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
        var seenIds = new HashSet<int>();
        var matches = new List<(int Id, string Name)>();
        var client = _httpClientFactory.CreateClient(HttpClientName);

        foreach (var q in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(3))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var url = $"https://archive.ics.uci.edu/api/datasets/list?search={Uri.EscapeDataString(q.Trim())}";
                using var resp = await client.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in data.EnumerateArray())
                {
                    if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;
                    var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? $"UCI #{id}" : $"UCI #{id}";
                    if (seenIds.Add(id))
                        matches.Add((id, name));
                    if (matches.Count >= Math.Max(6, maxResults * 2))
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogDebug(ex, "UCI search failed for '{Query}'.", q); }
        }

        using var throttle = new SemaphoreSlim(3, 3);
        var tasks = matches.Take(Math.Max(4, maxResults)).Select(async m =>
        {
            await throttle.WaitAsync(ct);
            try { return await InspectAsync(client, m.Id, m.Name, ct); }
            finally { throttle.Release(); }
        });

        return (await Task.WhenAll(tasks)).Where(x => x is not null).Select(x => x!).Take(maxResults).ToList();
    }

    private async Task<DatasetCandidateInfo?> InspectAsync(HttpClient client, int id, string fallbackName, CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync($"https://archive.ics.uci.edu/api/dataset?id={id}", ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object)
                return null;

            var name = d.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? fallbackName : fallbackName;
            var repoUrl = d.TryGetProperty("repository_url", out var rEl) ? rEl.GetString() ?? $"https://archive.ics.uci.edu/dataset/{id}" : $"https://archive.ics.uci.edu/dataset/{id}";
            var dataUrl = d.TryGetProperty("data_url", out var duEl) && duEl.ValueKind == JsonValueKind.String ? duEl.GetString() : null;
            var abs = d.TryGetProperty("abstract", out var abEl) && abEl.ValueKind == JsonValueKind.String ? abEl.GetString() : null;
            var area = d.TryGetProperty("area", out var arEl) && arEl.ValueKind == JsonValueKind.String ? arEl.GetString() : null;
            var numInstances = d.TryGetProperty("num_instances", out var niEl) && niEl.TryGetInt64(out var ni) && ni > 0 ? ni : (long?)null;

            var tags = new List<string>();
            if (!string.IsNullOrWhiteSpace(area)) tags.Add(area);
            if (d.TryGetProperty("tasks", out var tEl) && tEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tEl.EnumerateArray())
                {
                    var ts = t.GetString();
                    if (!string.IsNullOrWhiteSpace(ts)) tags.Add(ts);
                }
            }

            var files = new List<DatasetCandidateFile>();
            if (!string.IsNullOrWhiteSpace(dataUrl))
            {
                var fmt = CatalogHeaderProbe.InferFormatFromPath(dataUrl);
                if (fmt == DocumentKind.Unknown) fmt = DocumentKind.Csv;
                files.Add(new DatasetCandidateFile(
                    Path: Path.GetFileName(new Uri(dataUrl).AbsolutePath),
                    DownloadUrl: dataUrl,
                    Format: fmt,
                    Split: null,
                    SizeBytes: null,
                    Checksum: null,
                    EstimatedRows: numInstances));
            }

            var (cols, sampleRows) = !string.IsNullOrWhiteSpace(dataUrl)
                ? await CatalogHeaderProbe.ProbeTabularUrlAsync(client, dataUrl, DocumentKind.Csv, ct)
                : ([], []);

            return new DatasetCandidateInfo(
                CanonicalKey: DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.Uci, id.ToString(), repoUrl),
                Platform: DiscoveryMethod.Uci,
                ExternalId: id.ToString(),
                Title: name,
                DatasetPageUrl: repoUrl,
                PrimaryDownloadUrl: dataUrl,
                Description: abs,
                Modality: DatasetModality.Tabular,
                PrimaryFormat: files.FirstOrDefault()?.Format ?? DocumentKind.Csv,
                TotalSizeBytes: null,
                EstimatedRowCount: numInstances,
                Columns: cols,
                Files: files,
                Tags: tags.Take(10).ToList(),
                SampleRows: sampleRows,
                License: "CC BY 4.0 (UCI)",
                RequiresAuth: false,
                PopularityHint: 0.75);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "UCI inspect failed for dataset #{Id}.", id);
            return null;
        }
    }
}
