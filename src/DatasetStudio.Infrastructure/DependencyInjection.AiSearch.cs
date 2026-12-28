using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Ai;
using DatasetStudio.Infrastructure.Extraction;
using DatasetStudio.Infrastructure.Search;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Infrastructure;

public static partial class DependencyInjection
{
    static partial void AddAiAndSearchInternal(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient(GeminiProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
        });

        services.AddHttpClient(TavilySearchProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddHttpClient(FirecrawlSearchProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(45);
        });

        services.AddHttpClient(GeminiGroundedSearchProvider.RedirectClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        });

        services.AddHttpClient(HuggingFaceDatasetProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(12);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        });

        services.AddHttpClient(GitHubDatasetSearchProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        });

        services.AddHttpClient(KaggleDatasetProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        });

        services.AddHttpClient(UciDatasetProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        });

        services.AddHttpClient(ZenodoDatasetProvider.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        });

        services.AddScoped<IAiExtractionProvider, GeminiProvider>();
        services.AddScoped<ISearchProvider, TavilySearchProvider>();
        services.AddScoped<ISearchProvider, FirecrawlSearchProvider>();
        services.AddScoped<ISearchProvider, GeminiGroundedSearchProvider>();
        services.AddScoped<IScrapeProvider, FirecrawlScrapeProvider>();

        services.AddSingleton<HuggingFaceDatasetProvider>();
        services.AddSingleton<GitHubDatasetSearchProvider>();
        services.AddScoped<KaggleDatasetProvider>();
        services.AddScoped<IKaggleKeyTester>(sp => sp.GetRequiredService<KaggleDatasetProvider>());
        services.AddSingleton<UciDatasetProvider>();
        services.AddSingleton<ZenodoDatasetProvider>();

        services.AddScoped<IDatasetCatalogProvider>(sp => sp.GetRequiredService<HuggingFaceDatasetProvider>());
        services.AddScoped<IDatasetCatalogProvider>(sp => sp.GetRequiredService<KaggleDatasetProvider>());
        services.AddScoped<IDatasetCatalogProvider>(sp => sp.GetRequiredService<GitHubDatasetSearchProvider>());
        services.AddScoped<IDatasetCatalogProvider>(sp => sp.GetRequiredService<UciDatasetProvider>());
        services.AddScoped<IDatasetCatalogProvider>(sp => sp.GetRequiredService<ZenodoDatasetProvider>());

        services.AddScoped<ISourceDiscoveryService, SourceDiscoveryService>();
        services.AddScoped<IDatasetPreviewService, DatasetPreviewService>();
        services.AddScoped<IRecordExtractor, RecordExtractor>();
    }
}
