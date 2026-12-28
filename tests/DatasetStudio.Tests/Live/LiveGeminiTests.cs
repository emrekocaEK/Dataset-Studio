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
            [], [hfProvider, ghProvider], credStore, normalizer, aiProvider);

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

    [SkippableFact]
    public async Task LiveSmartDiscovery_And_Preview100_Vs_FullDownload_32561Rows()
    {
        var baseCs = Environment.GetEnvironmentVariable("DATASETSTUDIO_TEST_CONNECTION");
        Skip.If(string.IsNullOrWhiteSpace(baseCs),
            "DATASETSTUDIO_TEST_CONNECTION is not set; skipping live full download comparison test.");

        await using var db = await DatasetStudio.Tests.E2E.ThrowawayDatabase.CreateAsync();
        await using var factory = new DatasetStudio.Tests.E2E.DatasetStudioWebFactory(db.ConnectionString);
        await factory.WaitForDatabaseReadyAsync();
        using var http = new DatasetStudio.Tests.E2E.AntiforgeryHttpClient(factory);

        // Register Admin
        using (var reg = await http.PostFormAsync("/Account/Register", "/Account/Register",
        [
            new("DisplayName", "Live Admin"),
            new("Email", "live@datasetstudio.test"),
            new("Password", "StrongPassword123!"),
            new("ConfirmPassword", "StrongPassword123!")
        ]))
        {
            Assert.True(DatasetStudio.Tests.E2E.AntiforgeryHttpClient.IsRedirect(reg.StatusCode));
        }

        // 1. Smart catalog discovery for "adult census income"
        Guid candidateId;
        using (var searchResp = await http.PostJsonAsync("/Discovery", "/Discovery/SearchCatalog", new
        {
            topic = "adult census income",
            requestedColumnsText = "age, education, occupation, income",
            maxResults = 12
        }))
        {
            var body = await searchResp.Content.ReadAsStringAsync();
            Assert.True(searchResp.StatusCode == System.Net.HttpStatusCode.OK, $"SearchCatalog failed: {body}");
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var candidates = doc.RootElement.GetProperty("candidates");
            Assert.True(candidates.GetArrayLength() > 0, "Expected catalog candidates.");

            System.Text.Json.JsonElement? adult = null;
            foreach (var c in candidates.EnumerateArray())
            {
                var extId = c.GetProperty("externalId").GetString() ?? "";
                if (extId.Equals("scikit-learn/adult-census-income", StringComparison.OrdinalIgnoreCase))
                {
                    adult = c;
                    break;
                }
            }

            Assert.True(adult.HasValue, "Expected scikit-learn/adult-census-income in catalog discovery results.");
            var a = adult.Value;
            candidateId = a.GetProperty("id").GetGuid();
            Assert.Equal("HighMatch", a.GetProperty("relevance").GetString());
            Assert.Equal(32561, a.GetProperty("estimatedRowCount").GetInt64());
            Assert.Equal(15, a.GetProperty("columnCount").GetInt32());

            // Verify NO /rows preview endpoint is ever listed as a downloadable file
            foreach (var f in a.GetProperty("files").EnumerateArray())
            {
                var dlUrl = f.GetProperty("downloadUrl").GetString() ?? "";
                Assert.DoesNotContain("datasets-server.huggingface.co/rows", dlUrl, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 2. Read-only 100-row Preview -> MUST return 100 rows and write 0 rows to DatasetRecords!
        using (var pvResp = await http.PostJsonAsync("/Discovery", "/Discovery/PreviewCandidate", new { candidateId, maxRows = 100 }))
        {
            var body = await pvResp.Content.ReadAsStringAsync();
            Assert.True(pvResp.StatusCode == System.Net.HttpStatusCode.OK, $"PreviewCandidate failed: {body}");
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var pv = doc.RootElement.GetProperty("preview");
            Assert.True(pv.GetProperty("isPreviewOnly").GetBoolean());
            Assert.Equal(100, pv.GetProperty("previewRowCount").GetInt32());
            Assert.Equal(32561, pv.GetProperty("totalEstimatedRows").GetInt64());
        }

        await using (var conn = await db.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" """;
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        // 3. Full Dataset Download -> MUST stream original Parquet and persist ALL 32,561 rows!
        Guid jobId;
        Guid projectId;
        using (var dlResp = await http.PostJsonAsync("/Discovery", "/Discovery/DownloadCandidate", new
        {
            candidateId,
            createNewProject = true,
            newProjectName = "Adult Census Full Live",
            downloadMode = "FullDataset",
            confirmLargeDownload = true
        }))
        {
            var body = await dlResp.Content.ReadAsStringAsync();
            Assert.True(dlResp.StatusCode == System.Net.HttpStatusCode.OK, $"DownloadCandidate failed: {body}");
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var res = doc.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("started").GetBoolean());
            jobId = res.GetProperty("jobId").GetGuid();
            projectId = res.GetProperty("projectId").GetGuid();
        }

        var jsonOpts = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        DatasetStudio.Application.Dtos.JobProgressDto? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var pr = await http.GetAsync($"/ResearchJobs/Progress/{jobId}");
            if (pr.StatusCode == System.Net.HttpStatusCode.OK)
            {
                last = System.Text.Json.JsonSerializer.Deserialize<DatasetStudio.Application.Dtos.JobProgressDto>(
                    await pr.Content.ReadAsStringAsync(), jsonOpts);
                if (last is not null && last.Status is ResearchJobStatus.Completed or ResearchJobStatus.Failed)
                    break;
            }
            await Task.Delay(500);
        }

        Assert.NotNull(last);
        Assert.Equal(ResearchJobStatus.Completed, last!.Status);
        Assert.Equal(32561, last.RecordCount);

        await using (var conn = await db.OpenConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT COUNT(*) FROM "DatasetRecords" WHERE "ProjectId" = @pid""";
            cmd.Parameters.AddWithValue("pid", projectId);
            Assert.Equal(32561L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));

            cmd.CommandText = """SELECT "VerifiedRowCount", "ProcessingStage" FROM "Sources" WHERE "JobId" = @jid""";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("jid", jobId);
            await using var rdr = await cmd.ExecuteReaderAsync();
            Assert.True(await rdr.ReadAsync());
            Assert.Equal(32561, rdr.GetInt32(0));
            Assert.Equal("Completed", rdr.GetString(1));
        }
    }
}
