using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Search;

public sealed class SourceDiscoveryService : ISourceDiscoveryService
{
    private static readonly ProviderKind[] ProviderOrder =
    [
        ProviderKind.Tavily,
        ProviderKind.Firecrawl,
        ProviderKind.Gemini
    ];

    private readonly IEnumerable<ISearchProvider> _providers;
    private readonly ICredentialStore _credentialStore;
    private readonly IUrlNormalizer _urlNormalizer;

    public SourceDiscoveryService(
        IEnumerable<ISearchProvider> providers,
        ICredentialStore credentialStore,
        IUrlNormalizer urlNormalizer)
    {
        _providers = providers;
        _credentialStore = credentialStore;
        _urlNormalizer = urlNormalizer;
    }

    public async Task<DiscoveryResult> DiscoverAsync(
        string topic,
        IReadOnlyList<ColumnDefinition>? columns,
        int maxResults,
        SearchContext context,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var providersUsed = new List<ProviderKind>();
        var hits = new List<SearchHit>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(topic))
        {
            return new DiscoveryResult(false, [], [], ["Search topic is empty."]);
        }

        var query = BuildQuery(topic, columns);
        var providerMap = _providers.ToDictionary(p => p.Kind, p => p);
        var configuredAny = false;
        var targetCount = Math.Max(1, maxResults);

        foreach (var kind in ProviderOrder)
        {
            if (hits.Count >= targetCount)
                break;

            var key = await _credentialStore.GetKeyAsync(context.UserId, kind, ct);
            if (string.IsNullOrWhiteSpace(key))
                continue;

            if (!providerMap.TryGetValue(kind, out var provider))
                continue;

            configuredAny = true;
            var remaining = targetCount - hits.Count;
            var searchResult = await provider.SearchAsync(query, remaining, context, ct);
            if (!searchResult.Success)
            {
                if (!string.IsNullOrWhiteSpace(searchResult.Error))
                    warnings.Add($"{kind}: {searchResult.Error}");
                continue;
            }

            providersUsed.Add(kind);
            foreach (var hit in searchResult.Hits)
            {
                if (!_urlNormalizer.TryNormalize(hit.Url, out var normalizedUrl, out _))
                    continue;

                if (seenUrls.Add(normalizedUrl))
                {
                    hits.Add(hit with { Url = normalizedUrl });
                    if (hits.Count >= targetCount)
                        break;
                }
            }
        }

        if (!configuredAny)
        {
            warnings.Add("No search provider API key is configured. Configure Tavily, Firecrawl, or Gemini in Settings.");
            return new DiscoveryResult(false, [], [], warnings);
        }

        return new DiscoveryResult(hits.Count > 0, hits, providersUsed, warnings);
    }

    private static string BuildQuery(string topic, IReadOnlyList<ColumnDefinition>? columns)
    {
        var baseTopic = topic.Trim();
        if (columns is null || columns.Count == 0)
            return baseTopic;

        var colHints = columns
            .Select(c => string.IsNullOrWhiteSpace(c.DisplayName) ? c.Name : c.DisplayName)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(5)
            .ToList();

        return colHints.Count == 0
            ? baseTopic
            : $"{baseTopic} {string.Join(" ", colHints)}";
    }
}
