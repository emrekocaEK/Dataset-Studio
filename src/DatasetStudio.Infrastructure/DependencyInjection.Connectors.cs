using System.Net;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Connectors;
using DatasetStudio.Infrastructure.Parsing;
using DatasetStudio.Infrastructure.Security;
using DatasetStudio.Infrastructure.Settings;
using DatasetStudio.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DatasetStudio.Infrastructure;

public static partial class DependencyInjection
{
    static partial void AddConnectorsInternal(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient(HttpWebFetcher.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        });

        services.AddHttpClient(RobotsPolicy.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        });

        services.AddHttpClient(StreamingFileDownloader.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false
        });

        services.AddSingleton<IUrlNormalizer, UrlNormalizer>();
        services.AddSingleton<IWebFetcher, HttpWebFetcher>();
        services.AddSingleton<StreamingFileDownloader>();
        services.AddSingleton<IRobotsPolicy, RobotsPolicy>();
        services.AddSingleton<IDocumentTypeDetector, DocumentTypeDetector>();

        services.AddSingleton<IDocumentParser, HtmlParser>();
        services.AddSingleton<IDocumentParser, CsvParser>();
        services.AddSingleton<IDocumentParser, JsonParser>();
        services.AddSingleton<IDocumentParser, JsonlParser>();
        services.AddSingleton<IDocumentParser, XlsxParser>();
        services.AddSingleton<IDocumentParser, PdfParser>();
        services.AddSingleton<IDocumentParser, ParquetParser>();
        services.AddSingleton<ZipDatasetUnpacker>();

        services.AddSingleton<IFileStorage, LocalFileStorage>();
        services.AddScoped<ICredentialStore, CredentialStore>();
        services.AddScoped<ISettingsStore, SettingsStore>();
    }
}
