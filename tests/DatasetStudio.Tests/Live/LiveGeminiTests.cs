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
}
