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

        services.AddScoped<IAiExtractionProvider, GeminiProvider>();
        services.AddScoped<ISearchProvider, TavilySearchProvider>();
        services.AddScoped<ISearchProvider, FirecrawlSearchProvider>();
        services.AddScoped<ISearchProvider, GeminiGroundedSearchProvider>();
        services.AddScoped<IScrapeProvider, FirecrawlScrapeProvider>();
        services.AddScoped<ISourceDiscoveryService, SourceDiscoveryService>();
        services.AddScoped<IRecordExtractor, RecordExtractor>();
    }
}
