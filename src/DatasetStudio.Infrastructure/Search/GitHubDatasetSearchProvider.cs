using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class GitHubDatasetSearchProvider : IDatasetCatalogProvider
{
    public const string HttpClientName = "DatasetStudio.GitHubSearch";
    private const long MinFileBytes = 200;
    private static readonly string[] DataExtensions = [".parquet", ".csv", ".tsv", ".jsonl", ".json", ".xlsx"];

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "package-lock.json", "tsconfig.json", "appsettings.json", "composer.json",
        "manifest.json", "bower.json", "jsconfig.json", "launch.json", "settings.json",
        "sample_submission.csv", "samplesubmission.csv", "submission.csv"
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GitHubDatasetSearchProvider> _logger;

    public DiscoveryMethod Platform => DiscoveryMethod.GitHub;

    public GitHubDatasetSearchProvider(IHttpClientFactory httpClientFactory, ILogger<GitHubDatasetSearchProvider> logger)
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
        var candidates = new List<DatasetCandidateInfo>();
        var seenRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var client = _httpClientFactory.CreateClient(HttpClientName);

        foreach (var rawQuery in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(3))
        {
            if (candidates.Count >= maxResults || ct.IsCancellationRequested)
                break;

            var queryTokens = rawQuery.Split([' ', '_', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length >= 3)
                .Select(t => t.ToLowerInvariant())
                .ToList();

            try
            {
                var searchUrl = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(rawQuery.Trim() + " dataset csv")}&sort=stars&per_page=5";
                using var resp = await client.GetAsync(searchUrl, ct);
                if (!resp.IsSuccessStatusCode)
                    continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var repo in items.EnumerateArray())
                {
                    if (candidates.Count >= maxResults)
                        break;

                    var fullName = repo.TryGetProperty("full_name", out var fnEl) ? fnEl.GetString() : null;
                    var defaultBranch = repo.TryGetProperty("default_branch", out var brEl) ? brEl.GetString() : "main";
                    var stars = repo.TryGetProperty("stargazers_count", out var stEl) && stEl.TryGetInt32(out var st) ? st : 0;
                    var desc = repo.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
                    var htmlUrl = repo.TryGetProperty("html_url", out var hEl) ? hEl.GetString() : $"https://github.com/{fullName}";
                    string? license = null;
                    if (repo.TryGetProperty("license", out var licObj) && licObj.ValueKind == JsonValueKind.Object &&
                        licObj.TryGetProperty("spdx_id", out var spdx))
                    {
                        var sp = spdx.GetString();
                        if (!string.IsNullOrWhiteSpace(sp) && !string.Equals(sp, "NOASSERTION", StringComparison.OrdinalIgnoreCase))
                            license = sp;
                    }
                    var tags = new List<string>();
                    if (repo.TryGetProperty("topics", out var tpEl) && tpEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in tpEl.EnumerateArray())
                        {
                            var ts = t.GetString();
                            if (!string.IsNullOrWhiteSpace(ts)) tags.Add(ts);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(defaultBranch) || !seenRepos.Add(fullName))
                        continue;

                    var files = await FindDataFilesAsync(client, fullName, defaultBranch, queryTokens, ct);
                    if (files.Count == 0)
                        continue;

                    var readme = await FetchReadmeExcerptAsync(client, fullName, ct);
                    var fullDesc = !string.IsNullOrWhiteSpace(readme)
                        ? $"{desc}\n\n{readme}".Trim()
                        : desc;

                    var primary = files[0];
                    var (cols, sampleRows) = await CatalogHeaderProbe.ProbeTabularUrlAsync(client, primary.DownloadUrl, primary.Format, ct);
                    var totalSize = files.Sum(f => f.SizeBytes ?? 0);
                    var modality = CatalogHeaderProbe.InferModality(tags, files.Select(f => f.Path), cols);

                    candidates.Add(new DatasetCandidateInfo(
                        CanonicalKey: DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.GitHub, fullName, htmlUrl ?? $"https://github.com/{fullName}"),
                        Platform: DiscoveryMethod.GitHub,
                        ExternalId: fullName,
                        Title: fullName,
                        DatasetPageUrl: htmlUrl ?? $"https://github.com/{fullName}",
                        PrimaryDownloadUrl: primary.DownloadUrl,
                        Description: fullDesc is { Length: > 4000 } ? fullDesc[..4000] : fullDesc,
                        Modality: modality,
                        PrimaryFormat: primary.Format,
                        TotalSizeBytes: totalSize > 0 ? totalSize : null,
                        EstimatedRowCount: null,
                        Columns: cols,
                        Files: files,
                        Tags: tags.Take(15).ToList(),
                        SampleRows: sampleRows,
                        License: license,
                        RequiresAuth: false,
                        PopularityHint: stars > 0 ? Math.Min(1.0, Math.Log10(stars + 1) / 4.0) : 0.0));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogDebug(ex, "GitHub dataset search failed for query '{Query}'.", rawQuery); }
        }

        return candidates;
    }

    public async Task<IReadOnlyList<SearchHit>> SearchDatasetsAsync(
        IReadOnlyList<string> queries,
        int maxResults,
        CancellationToken ct = default)
    {
        var catalog = await SearchCatalogAsync(queries, maxResults, Guid.Empty, ct);
        var hits = new List<SearchHit>();
        foreach (var c in catalog)
        {
            foreach (var f in c.Files.Take(2))
            {
                if (hits.Count >= maxResults) break;
                hits.Add(new SearchHit(
                    f.DownloadUrl,
                    $"{c.ExternalId}: {Path.GetFileName(f.Path)}",
                    $"{f.Format.ToString().ToUpperInvariant()} • {CatalogHeaderProbe.FormatBytesCompact(f.SizeBytes) ?? "?"} • {c.Description?.Replace('\n', ' ')[..Math.Min(120, c.Description.Length)]}",
                    Math.Clamp(0.65 + c.PopularityHint * 0.30, 0.65, 0.95),
                    ProviderKind.Gemini,
                    DiscoveryMethod.GitHub));
            }
        }
        return hits;
    }

    private async Task<string?> FetchReadmeExcerptAsync(HttpClient client, string fullName, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{fullName}/readme");
            req.Headers.Accept.Clear();
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github.raw+json");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return null;
            var text = await resp.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? null : text.Length > 3000 ? text[..3000] : text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task<List<DatasetCandidateFile>> FindDataFilesAsync(
        HttpClient client,
        string fullName,
        string branch,
        List<string> queryTokens,
        CancellationToken ct)
    {
        try
        {
            var treeUrl = $"https://api.github.com/repos/{fullName}/git/trees/{Uri.EscapeDataString(branch)}?recursive=1";
            using var resp = await client.GetAsync(treeUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return [];

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array)
                return [];

            var candidates = new List<(string Path, long Size, string? Sha, DocumentKind Fmt, int Score)>();
            foreach (var node in tree.EnumerateArray())
            {
                var type = node.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (!string.Equals(type, "blob", StringComparison.OrdinalIgnoreCase)) continue;

                var path = node.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                var size = node.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) ? s : 0;
                var sha = node.TryGetProperty("sha", out var shEl) ? shEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(path) || size < MinFileBytes) continue;

                var fileName = Path.GetFileName(path);
                if (IgnoredFileNames.Contains(fileName) || fileName.StartsWith(".")) continue;
                var lowerPath = path.ToLowerInvariant();
                if (lowerPath.Contains("node_modules/", StringComparison.Ordinal) ||
                    lowerPath.Contains("/.github/", StringComparison.Ordinal) ||
                    lowerPath.StartsWith(".github/", StringComparison.Ordinal) ||
                    lowerPath.Contains("lock.json", StringComparison.Ordinal))
                    continue;

                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (!DataExtensions.Contains(ext)) continue;

                var fmt = CatalogHeaderProbe.InferFormatFromPath(path);
                var score = 0;
                foreach (var token in queryTokens)
                {
                    if (lowerPath.Contains(token, StringComparison.Ordinal))
                        score += 5;
                }
                if (lowerPath.Contains("data", StringComparison.Ordinal) || lowerPath.Contains("dataset", StringComparison.Ordinal) || lowerPath.Contains("train", StringComparison.Ordinal))
                    score += 3;
                if (fmt is DocumentKind.Parquet or DocumentKind.Csv) score += 3;
                if (lowerPath.Contains("fixture", StringComparison.Ordinal) || lowerPath.Contains("mock", StringComparison.Ordinal))
                    score -= 4;

                candidates.Add((path, size, sha, fmt, score));
            }

            return candidates
                .OrderByDescending(c => c.Score)
                .ThenByDescending(c => c.Size)
                .Take(10)
                .Select(c =>
                {
                    var escaped = string.Join('/', c.Path.Split('/').Select(Uri.EscapeDataString));
                    return new DatasetCandidateFile(
                        Path: c.Path,
                        DownloadUrl: $"https://raw.githubusercontent.com/{fullName}/{Uri.EscapeDataString(branch)}/{escaped}",
                        Format: c.Fmt,
                        Split: CatalogHeaderProbe.InferSplitFromPath(c.Path),
                        SizeBytes: c.Size,
                        Checksum: c.Sha);
                })
                .ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return []; }
    }
}
