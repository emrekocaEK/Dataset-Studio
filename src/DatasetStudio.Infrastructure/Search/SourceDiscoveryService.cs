using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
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

    private static readonly (string TurkishStem, string[] EnglishTerms)[] TrToEnDatasetTerms =
    [
        ("meme kanseri", ["breast cancer"]),
        ("akciğer kanseri", ["lung cancer"]),
        ("akciger kanseri", ["lung cancer"]),
        ("kanser", ["breast cancer", "cancer"]),
        ("diyabet", ["diabetes"]),
        ("şeker hastal", ["diabetes"]),
        ("seker hastal", ["diabetes"]),
        ("kalp", ["heart disease"]),
        ("inme", ["stroke prediction"]),
        ("felç", ["stroke prediction"]),
        ("böbrek", ["kidney disease"]),
        ("bobrek", ["kidney disease"]),
        ("hastalık", ["clinical disease"]),
        ("hastalik", ["clinical disease"]),
        ("klinik", ["clinical medical"]),
        ("hasta", ["patient medical"]),
        ("deprem", ["earthquake"]),
        ("konut", ["house prices"]),
        ("kira", ["rent prices"]),
        ("emlak", ["real estate prices"]),
        ("araç", ["car prices"]),
        ("araba", ["car prices"]),
        ("müşteri", ["customer churn"]),
        ("musteri", ["customer churn"]),
        ("kredi", ["credit risk"]),
        ("gelir", ["adult census income"]),
        ("finans", ["financial"]),
        ("film", ["movies"]),
        ("hava durumu", ["weather"]),
        ("maaş", ["salary"]),
        ("maas", ["salary"])
    ];

    private readonly IEnumerable<ISearchProvider> _providers;
    private readonly IEnumerable<IDatasetCatalogProvider> _catalogProviders;
    private readonly ICredentialStore _credentialStore;
    private readonly IUrlNormalizer _urlNormalizer;
    private readonly IAiExtractionProvider _aiProvider;

    public SourceDiscoveryService(
        IEnumerable<ISearchProvider> providers,
        IEnumerable<IDatasetCatalogProvider> catalogProviders,
        ICredentialStore credentialStore,
        IUrlNormalizer urlNormalizer,
        IAiExtractionProvider aiProvider)
    {
        _providers = providers;
        _catalogProviders = catalogProviders;
        _credentialStore = credentialStore;
        _urlNormalizer = urlNormalizer;
        _aiProvider = aiProvider;
    }

    public async Task<IReadOnlyList<DatasetCandidateInfo>> DiscoverCatalogAsync(
        string topic,
        IReadOnlyList<ColumnDefinition>? requestedColumns,
        int maxResults,
        SearchContext context,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return [];

        var targetCount = Math.Clamp(maxResults, 1, 50);
        var expandedQueries = await BuildExpandedQueriesAsync(topic, context.UserId, ct);
        var perPlatform = Math.Clamp((int)Math.Ceiling(targetCount / 2.0), 4, 10);

        // Query all official open dataset platforms in parallel (HF, Kaggle, GitHub, UCI, Zenodo)
        var tasks = _catalogProviders.Select(async provider =>
        {
            try
            {
                return await provider.SearchCatalogAsync(expandedQueries, perPlatform, context.UserId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return [];
            }
        });

        var allBatches = await Task.WhenAll(tasks);
        var raw = allBatches.SelectMany(b => b).ToList();

        // Deep relevance scoring + cross-URL canonical deduplication
        var evaluated = raw
            .Select(c => DatasetRelevanceEvaluator.Evaluate(c, topic, expandedQueries, requestedColumns))
            .ToList();

        var deduped = DatasetCanonicalizer.Deduplicate(evaluated);

        return deduped
            .OrderBy(c => c.Relevance switch
            {
                DatasetRelevance.HighMatch => 0,
                DatasetRelevance.PartialMatch => 1,
                _ => 2
            })
            .ThenByDescending(c => c.RelevanceScore)
            .ThenByDescending(c => c.EstimatedRowCount ?? 0)
            .Take(targetCount)
            .ToList();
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
            return new DiscoveryResult(false, [], [], ["Search topic is empty."], []);
        }

        var targetCount = Math.Max(1, maxResults);
        var candidates = await DiscoverCatalogAsync(topic, columns, targetCount, context, ct);

        // Convert HighMatch & PartialMatch candidates into SearchHits (using FULL file URLs, never /rows preview!)
        // Pass 1: take the single best full file from each DISTINCT candidate first so TargetDatasetCount collects distinct datasets.
        var eligible = candidates.Where(c => c.Relevance != DatasetRelevance.Irrelevant && c.Files.Count > 0).ToList();
        foreach (var cand in eligible)
        {
            if (hits.Count >= targetCount)
                break;

            var f = cand.Files[0];
            if (!_urlNormalizer.TryNormalize(f.DownloadUrl, out var normalizedUrl, out _))
                continue;
            if (!seenUrls.Add(normalizedUrl))
                continue;

            var snippet = $"{cand.Platform} • {f.Format.ToString().ToUpperInvariant()} • {CatalogHeaderProbe.FormatBytesCompact(f.SizeBytes) ?? "?"} • {cand.RelevanceReason}";
            hits.Add(new SearchHit(
                normalizedUrl,
                cand.Title,
                snippet,
                cand.RelevanceScore,
                ProviderKind.Gemini,
                cand.Platform));
        }

        // Pass 2: if still under targetCount, include secondary files from multi-file datasets.
        if (hits.Count < targetCount)
        {
            foreach (var cand in eligible)
            {
                if (hits.Count >= targetCount)
                    break;

                var extraFiles = cand.Platform == DiscoveryMethod.HuggingFace
                    ? cand.Files.Skip(1).Take(2)
                    : cand.Files.Skip(1).Take(1);

                foreach (var f in extraFiles)
                {
                    if (hits.Count >= targetCount)
                        break;
                    if (!_urlNormalizer.TryNormalize(f.DownloadUrl, out var normalizedUrl, out _))
                        continue;
                    if (!seenUrls.Add(normalizedUrl))
                        continue;

                    var snippet = $"{cand.Platform} • {f.Format.ToString().ToUpperInvariant()} • {CatalogHeaderProbe.FormatBytesCompact(f.SizeBytes) ?? "?"} • {cand.RelevanceReason}";
                    hits.Add(new SearchHit(
                        normalizedUrl,
                        $"{cand.Title} ({Path.GetFileName(f.Path)})",
                        snippet,
                        cand.RelevanceScore,
                        ProviderKind.Gemini,
                        cand.Platform));
                }
            }
        }

        // Configured external web search providers (Tavily -> Firecrawl -> Gemini Grounded Search)
        if (hits.Count < targetCount)
        {
            var expandedQueries = await BuildExpandedQueriesAsync(topic, context.UserId, ct);
            var query = BuildQuery(expandedQueries.FirstOrDefault() ?? topic, columns);
            var providerMap = _providers.ToDictionary(p => p.Kind, p => p);

            foreach (var kind in ProviderOrder)
            {
                if (hits.Count >= targetCount)
                    break;

                var key = await _credentialStore.GetKeyAsync(context.UserId, kind, ct);
                if (string.IsNullOrWhiteSpace(key))
                    continue;

                if (!providerMap.TryGetValue(kind, out var provider))
                    continue;

                var remaining = targetCount - hits.Count;
                var searchResult = await provider.SearchAsync(query, remaining, context, ct);
                if (!searchResult.Success)
                {
                    if (!string.IsNullOrWhiteSpace(searchResult.Error))
                    {
                        var isQuota = searchResult.Error.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                                      searchResult.Error.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase) ||
                                      searchResult.Error.Contains("quota", StringComparison.OrdinalIgnoreCase);
                        if (!(isQuota && hits.Count > 0))
                        {
                            warnings.Add($"{kind}: {searchResult.Error}");
                        }
                    }
                    continue;
                }

                providersUsed.Add(kind);
                AddUniqueHits(searchResult.Hits, hits, seenUrls, targetCount);
            }
        }

        if (hits.Count == 0 && candidates.Count == 0 && warnings.Count == 0)
        {
            warnings.Add("Bu konu için açık veri seti bulunamadı. Daha genel/İngilizce bir konu yazın, doğrudan CSV/Parquet URL ekleyin veya Ayarlar'dan API anahtarı girin.");
        }

        return new DiscoveryResult(hits.Count > 0 || candidates.Count > 0, hits, providersUsed, warnings, candidates);
    }

    private void AddUniqueHits(IEnumerable<SearchHit> incoming, List<SearchHit> target, HashSet<string> seenUrls, int targetCount)
    {
        foreach (var hit in incoming)
        {
            if (target.Count >= targetCount)
                break;

            if (!_urlNormalizer.TryNormalize(hit.Url, out var normalizedUrl, out _))
                continue;

            if (seenUrls.Add(normalizedUrl))
            {
                target.Add(hit with { Url = normalizedUrl });
            }
        }
    }

    private async Task<List<string>> BuildExpandedQueriesAsync(string topic, Guid userId, CancellationToken ct)
    {
        var queries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? q)
        {
            if (string.IsNullOrWhiteSpace(q))
                return;
            var cleaned = q.Trim();
            if (seen.Add(cleaned))
                queries.Add(cleaned);
        }

        try
        {
            var aiQueries = await _aiProvider.ExpandDatasetQueriesAsync(topic, userId, ct);
            foreach (var q in aiQueries)
                Add(q);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* graceful fallback */ }

        var lowerTopic = topic.ToLower(System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));
        foreach (var (stem, englishTerms) in TrToEnDatasetTerms)
        {
            if (lowerTopic.Contains(stem, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var term in englishTerms)
                    Add(term);
            }
        }

        Add(topic);
        return queries;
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
