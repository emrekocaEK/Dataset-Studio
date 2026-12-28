using System.Text.RegularExpressions;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Processing;

public static partial class DatasetCanonicalizer
{
    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlphaNum();

    public static string BuildCanonicalKey(DiscoveryMethod platform, string? externalId, string url)
    {
        var ext = externalId?.Trim();
        if (!string.IsNullOrWhiteSpace(ext))
        {
            return platform switch
            {
                DiscoveryMethod.HuggingFace => $"hf:{ext.ToLowerInvariant().Trim('/')}",
                DiscoveryMethod.Kaggle => $"kaggle:{ext.ToLowerInvariant().Trim('/')}",
                DiscoveryMethod.GitHub => $"gh:{ext.ToLowerInvariant().Trim('/')}",
                DiscoveryMethod.Uci => $"uci:{ext.ToLowerInvariant().Trim('/')}",
                DiscoveryMethod.Zenodo => $"zenodo:{ext.ToLowerInvariant().Trim('/')}",
                _ => NormalizeUrlKey(url)
            };
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var host = uri.Host.ToLowerInvariant();
            var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (host is "huggingface.co" or "datasets-server.huggingface.co")
            {
                if (segs.Length >= 3 && segs[0].Equals("datasets", StringComparison.OrdinalIgnoreCase))
                    return $"hf:{segs[1].ToLowerInvariant()}/{segs[2].ToLowerInvariant()}";
                if (segs.Length >= 4 && segs[0].Equals("api", StringComparison.OrdinalIgnoreCase) && segs[1].Equals("datasets", StringComparison.OrdinalIgnoreCase))
                    return $"hf:{segs[2].ToLowerInvariant()}/{segs[3].ToLowerInvariant()}";
            }

            if (host.EndsWith("kaggle.com", StringComparison.OrdinalIgnoreCase) && segs.Length >= 3 && segs[0].Equals("datasets", StringComparison.OrdinalIgnoreCase))
                return $"kaggle:{segs[1].ToLowerInvariant()}/{segs[2].ToLowerInvariant()}";

            if (host is "github.com" or "raw.githubusercontent.com" && segs.Length >= 2)
                return $"gh:{segs[0].ToLowerInvariant()}/{segs[1].ToLowerInvariant()}";

            if (host.Equals("archive.ics.uci.edu", StringComparison.OrdinalIgnoreCase) && segs.Length >= 2 && segs[0].Equals("dataset", StringComparison.OrdinalIgnoreCase))
                return $"uci:{segs[1].ToLowerInvariant()}";

            if (host.Equals("zenodo.org", StringComparison.OrdinalIgnoreCase) && segs.Length >= 2 && segs[0].Equals("records", StringComparison.OrdinalIgnoreCase))
                return $"zenodo:{segs[1].ToLowerInvariant()}";
        }

        return NormalizeUrlKey(url);
    }

    public static string NormalizeTitleKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;
        var lower = title.ToLowerInvariant()
            .Replace("dataset", " ")
            .Replace("veri seti", " ")
            .Replace("data", " ");
        return NonAlphaNum().Replace(lower, " ").Trim();
    }

    public static IReadOnlyList<DatasetCandidateInfo> Deduplicate(IEnumerable<DatasetCandidateInfo> items)
    {
        var byKey = new Dictionary<string, DatasetCandidateInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            var key = string.IsNullOrWhiteSpace(item.CanonicalKey)
                ? BuildCanonicalKey(item.Platform, item.ExternalId, item.DatasetPageUrl)
                : item.CanonicalKey;

            var normalized = item with { CanonicalKey = key };
            if (!byKey.TryGetValue(key, out var existing) || IsRicher(normalized, existing))
            {
                byKey[key] = normalized;
            }
        }

        // Cross-platform mirror deduplication when normalized title + exact row count match (> 50 rows)
        var result = new List<DatasetCandidateInfo>();
        var mirrorKeys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in byKey.Values.OrderByDescending(i => i.RelevanceScore).ThenByDescending(i => i.Files.Count))
        {
            var titleKey = NormalizeTitleKey(item.Title);
            if (!string.IsNullOrWhiteSpace(titleKey) && item.EstimatedRowCount is > 50)
            {
                var mirrorKey = $"{titleKey}|{item.EstimatedRowCount}";
                if (mirrorKeys.TryGetValue(mirrorKey, out var idx))
                {
                    if (IsRicher(item, result[idx]))
                        result[idx] = item;
                    continue;
                }
                mirrorKeys[mirrorKey] = result.Count;
            }

            result.Add(item);
        }

        return result;
    }

    private static bool IsRicher(DatasetCandidateInfo candidate, DatasetCandidateInfo existing)
    {
        static int FormatRank(DocumentKind k) => k switch
        {
            DocumentKind.Parquet => 5,
            DocumentKind.Csv => 4,
            DocumentKind.Jsonl => 3,
            DocumentKind.Xlsx => 3,
            DocumentKind.Json => 2,
            DocumentKind.Zip => 2,
            _ => 0
        };

        var cScore = (candidate.Files.Count > 0 ? 10 : 0) + FormatRank(candidate.PrimaryFormat) +
                     (candidate.Columns.Count > 0 ? 5 : 0) + (candidate.EstimatedRowCount > 0 ? 3 : 0) +
                     (!string.IsNullOrWhiteSpace(candidate.Description) ? 2 : 0) + (!candidate.RequiresAuth ? 2 : 0);
        var eScore = (existing.Files.Count > 0 ? 10 : 0) + FormatRank(existing.PrimaryFormat) +
                     (existing.Columns.Count > 0 ? 5 : 0) + (existing.EstimatedRowCount > 0 ? 3 : 0) +
                     (!string.IsNullOrWhiteSpace(existing.Description) ? 2 : 0) + (!existing.RequiresAuth ? 2 : 0);
        return cScore > eScore;
    }

    private static string NormalizeUrlKey(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return $"url:{url.Trim().ToLowerInvariant()}";
        return $"url:{uri.Host.ToLowerInvariant()}{uri.AbsolutePath.TrimEnd('/').ToLowerInvariant()}";
    }
}
