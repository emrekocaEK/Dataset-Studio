using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DatasetStudio.Tests.Live;

[Trait("Category", "Live")]
public sealed class LiveGeminiTests
{
    private sealed class StubCredentialStore(string apiKey) : ICredentialStore
    {
        public Task<string?> GetKeyAsync(Guid userId, ProviderKind provider, CancellationToken ct = default) =>
            Task.FromResult<string?>(provider == ProviderKind.Gemini ? apiKey : null);

        public Task SetKeyAsync(Guid userId, ProviderKind provider, string plainKey, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task RemoveKeyAsync(Guid userId, ProviderKind provider, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<ProviderCredentialStatus>> GetStatusAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProviderCredentialStatus>>([]);
    }

    private sealed class StubSettingsStore : ISettingsStore
    {
        public Task<string?> GetAsync(string key, Guid? userId = null, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task SetAsync(string key, string value, Guid? userId = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyDictionary<string, string>> GetAllAsync(Guid? userId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    }

    [SkippableFact]
    public async Task GeminiProvider_TestKey_And_ExtractRecords_Live()
    {
        var apiKey = Environment.GetEnvironmentVariable("DATASETSTUDIO_E2E_GEMINI_KEY");
        Skip.If(string.IsNullOrWhiteSpace(apiKey),
            "DATASETSTUDIO_E2E_GEMINI_KEY is not set; skipping live Gemini API test.");

        var services = new ServiceCollection();
        services.AddHttpClient(GeminiProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
        });
        using var sp = services.BuildServiceProvider();

        var provider = new GeminiProvider(
            sp.GetRequiredService<IHttpClientFactory>(),
            new StubCredentialStore(apiKey!),
            new StubSettingsStore(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<GeminiProvider>.Instance);

        var (ok, error) = await provider.TestKeyAsync(apiKey!);
        Assert.True(ok, $"Gemini TestKeyAsync failed: {error}");

        var columns = new List<ColumnDefinition>
        {
            new() { Name = "name", DisplayName = "Product Name", DataType = ColumnDataType.Text, Required = true },
            new() { Name = "price", DisplayName = "Price", DataType = ColumnDataType.Decimal, Required = true },
            new() { Name = "currency", DisplayName = "Currency", DataType = ColumnDataType.Text }
        };

        var snippet = """
            Featured Products:
            - UltraBook Pro 14 laptop, priced at 1499.99 USD with 16GB RAM and OLED screen.
            - StudioSound Headphones, available for 299.50 USD with active noise cancellation.
            """;

        var context = new AiExtractionContext(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "https://example.local/products",
            "Electronics catalog");

        var result = await provider.ExtractRecordsAsync(snippet, columns, context);
        Assert.True(result.Success, $"Gemini ExtractRecordsAsync failed: {result.Error}");
        Assert.NotEmpty(result.Records);
    }

    [SkippableFact]
    public async Task AutonomousDiscovery_CancerDatasets_AutoSchema_Live()
    {
        var apiKey = Environment.GetEnvironmentVariable("DATASETSTUDIO_E2E_GEMINI_KEY");
        Skip.If(string.IsNullOrWhiteSpace(apiKey),
            "DATASETSTUDIO_E2E_GEMINI_KEY is not set; skipping live autonomous discovery test.");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient(GeminiProvider.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient(DatasetStudio.Infrastructure.Connectors.HttpWebFetcher.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        });
        services.AddHttpClient(DatasetStudio.Infrastructure.Search.HuggingFaceDatasetProvider.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        });
        services.AddHttpClient(DatasetStudio.Infrastructure.Search.GitHubDatasetSearchProvider.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        });

        using var sp = services.BuildServiceProvider();
        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        var credStore = new StubCredentialStore(apiKey!);
        var settingsStore = new StubSettingsStore();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        var aiProvider = new GeminiProvider(httpFactory, credStore, settingsStore, scopeFactory, NullLogger<GeminiProvider>.Instance);
        var hfProvider = new DatasetStudio.Infrastructure.Search.HuggingFaceDatasetProvider(httpFactory, NullLogger<DatasetStudio.Infrastructure.Search.HuggingFaceDatasetProvider>.Instance);
        var ghProvider = new DatasetStudio.Infrastructure.Search.GitHubDatasetSearchProvider(httpFactory, NullLogger<DatasetStudio.Infrastructure.Search.GitHubDatasetSearchProvider>.Instance);
        var normalizer = new DatasetStudio.Infrastructure.Connectors.UrlNormalizer();

        var discovery = new DatasetStudio.Infrastructure.Search.SourceDiscoveryService(
            [], credStore, normalizer, aiProvider, hfProvider, ghProvider);

        var discovered = await discovery.DiscoverAsync(
            "Kanser verilerinin toplanması", null, 6, new SearchContext(Guid.NewGuid()));

        Assert.True(discovered.Hits.Count > 0, $"Expected open cancer datasets to be discovered! Warnings: {string.Join(" | ", discovered.Warnings)}");

        var fetcher = new DatasetStudio.Infrastructure.Connectors.HttpWebFetcher(httpFactory);
        var detector = new DatasetStudio.Infrastructure.Parsing.DocumentTypeDetector();
        var parsers = new IDocumentParser[]
        {
            new DatasetStudio.Infrastructure.Parsing.CsvParser(),
            new DatasetStudio.Infrastructure.Parsing.JsonParser(),
            new DatasetStudio.Infrastructure.Parsing.JsonlParser(),
            new DatasetStudio.Infrastructure.Parsing.ParquetParser(),
            new DatasetStudio.Infrastructure.Parsing.XlsxParser(),
            new DatasetStudio.Infrastructure.Parsing.HtmlParser(normalizer)
        };
        var extractor = new DatasetStudio.Infrastructure.Extraction.RecordExtractor(aiProvider, NullLogger<DatasetStudio.Infrastructure.Extraction.RecordExtractor>.Instance);

        var totalRecords = 0;
        var discoveredCols = 0;
        foreach (var hit in discovered.Hits.Take(3))
        {
            var fetched = await fetcher.FetchAsync(new Uri(hit.Url));
            if (!fetched.Success || fetched.Content.Length == 0)
                continue;

            var kind = detector.Detect(hit.Url, fetched.ContentType, fetched.Content.AsSpan(0, Math.Min(4096, fetched.Content.Length)));
            var parser = parsers.FirstOrDefault(p => p.CanParse(kind));
            if (parser is null)
                continue;

            var parsed = parser.Parse(fetched.Content, new Uri(hit.Url));
            var extracted = await extractor.ExtractAsync(parsed, [], new ExtractionContext(
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), hit.Url, "Kanser verilerinin toplanması",
                new ResearchOptions { AutoSchema = true, UseAiExtraction = false }));

            if (extracted.Count > 0)
            {
                totalRecords += extracted.Count;
                discoveredCols = Math.Max(discoveredCols, extracted[0].DiscoveredColumns?.Count ?? 0);
                break;
            }
        }

        Assert.True(discoveredCols >= 5, $"Expected >= 5 auto-discovered cancer dataset columns, got {discoveredCols}.");
        Assert.True(totalRecords >= 10, $"Expected >= 10 extracted cancer dataset records, got {totalRecords}.");
    }
}
