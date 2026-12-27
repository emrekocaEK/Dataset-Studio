using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class GitHubDatasetSearchProvider
{
    public const string HttpClientName = "DatasetStudio.GitHubSearch";
    private const long MinFileBytes = 200;
    private const long MaxFileBytes = 15L * 1024 * 1024;
    private static readonly string[] TabularExtensions = [".csv", ".tsv", ".parquet", ".jsonl"];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GitHubDatasetSearchProvider> _logger;

    public GitHubDatasetSearchProvider(IHttpClientFactory httpClientFactory, ILogger<GitHubDatasetSearchProvider> logger)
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
        var seenRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var client = _httpClientFactory.CreateClient(HttpClientName);

        foreach (var rawQuery in queries.Where(q => !string.IsNullOrWhiteSpace(q)).Take(3))
        {
            if (hits.Count >= maxResults || ct.IsCancellationRequested)
                break;

            var queryTokens = rawQuery.Split([' ', '_', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length >= 3)
                .Select(t => t.ToLowerInvariant())
                .ToList();

            try
            {
                var searchUrl = $"https://api.github.com/search/repositories?q={Uri.EscapeDataString(rawQuery.Trim() + " dataset csv")}&sort=stars&per_page=4";
                using var resp = await client.GetAsync(searchUrl, ct);
                if (!resp.IsSuccessStatusCode)
                    continue;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var repo in items.EnumerateArray())
                {
                    if (hits.Count >= maxResults)
                        break;

                    var fullName = repo.TryGetProperty("full_name", out var fnEl) ? fnEl.GetString() : null;
                    var defaultBranch = repo.TryGetProperty("default_branch", out var brEl) ? brEl.GetString() : "main";
                    var stars = repo.TryGetProperty("stargazers_count", out var stEl) && stEl.TryGetInt32(out var st) ? st : 0;
                    var desc = repo.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;

                    if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(defaultBranch) || !seenRepos.Add(fullName))
                        continue;

                    var files = await FindTabularFilesAsync(client, fullName, defaultBranch, queryTokens, ct);
                    foreach (var (path, size) in files)
                    {
                        if (hits.Count >= maxResults)
                            break;

                        var escapedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
                        var rawUrl = $"https://raw.githubusercontent.com/{fullName}/{Uri.EscapeDataString(defaultBranch)}/{escapedPath}";
                        if (!seenUrls.Add(rawUrl))
                            continue;

                        var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                        var snippet = !string.IsNullOrWhiteSpace(desc)
                            ? $"{ext} • {size / 1024.0:0.#} KB • {Truncate(desc, 140)}"
                            : $"GitHub açık veri dosyası ({ext}, {size / 1024.0:0.#} KB, ★{stars})";

                        hits.Add(new SearchHit(
                            rawUrl,
                            $"{fullName}: {Path.GetFileName(path)}",
                            snippet,
                            stars > 0 ? Math.Min(0.95, 0.65 + Math.Log10(stars + 1) * 0.08) : 0.65,
                            ProviderKind.Gemini,
                            DiscoveryMethod.GitHub));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "GitHub dataset search failed for query '{Query}'.", rawQuery);
            }
        }

        return hits;
    }

    private async Task<List<(string Path, long Size)>> FindTabularFilesAsync(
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

            var candidates = new List<(string Path, long Size, int Score)>();
            foreach (var node in tree.EnumerateArray())
            {
                var type = node.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (!string.Equals(type, "blob", StringComparison.OrdinalIgnoreCase))
                    continue;

                var path = node.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                var size = node.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s) ? s : 0;
                if (string.IsNullOrWhiteSpace(path) || size < MinFileBytes || size > MaxFileBytes)
                    continue;

                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (!TabularExtensions.Contains(ext))
                    continue;

                var lowerPath = path.ToLowerInvariant();
                var score = 0;
                foreach (var token in queryTokens)
                {
                    if (lowerPath.Contains(token, StringComparison.Ordinal))
                        score += 5;
                }
                if (lowerPath.Contains("data", StringComparison.Ordinal) || lowerPath.Contains("dataset", StringComparison.Ordinal) || lowerPath.Contains("train", StringComparison.Ordinal))
                    score += 2;
                if (ext == ".csv" || ext == ".parquet")
                    score += 2;
                if (lowerPath.Contains("sample", StringComparison.Ordinal) || lowerPath.Contains("submission", StringComparison.Ordinal) || lowerPath.Contains("test", StringComparison.Ordinal))
                    score -= 2;

                candidates.Add((path, size, score));
            }

            return candidates
                .OrderByDescending(c => c.Score)
                .ThenByDescending(c => c.Size)
                .Take(2)
                .Select(c => (c.Path, c.Size))
                .ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private static string Truncate(string value, int maxLen)
        => value.Length <= maxLen ? value : value[..maxLen].TrimEnd() + "...";
}
