using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class FirecrawlScrapeProvider : IScrapeProvider
{
    private const string Endpoint = "https://api.firecrawl.dev/v2/scrape";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICredentialStore _credentialStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FirecrawlScrapeProvider> _logger;

    public FirecrawlScrapeProvider(
        IHttpClientFactory httpClientFactory,
        ICredentialStore credentialStore,
        IServiceScopeFactory scopeFactory,
        ILogger<FirecrawlScrapeProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credentialStore = credentialStore;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<ScrapeResult> ScrapeAsync(string url, Guid userId, Guid? projectId = null, Guid? jobId = null, CancellationToken ct = default)
    {
        var apiKey = await _credentialStore.GetKeyAsync(userId, ProviderKind.Firecrawl, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return new ScrapeResult(false, null, null, null, 0, "Firecrawl API key is not configured.");

        var payload = new JsonObject
        {
            ["url"] = url,
            ["formats"] = new JsonArray("markdown", "html")
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var client = _httpClientFactory.CreateClient(FirecrawlSearchProvider.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await client.SendAsync(request, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!response.IsSuccessStatusCode)
            {
                var err = GeminiProvider.SanitizeError(
                    GeminiProvider.ExtractApiErrorMessage(raw) ?? $"HTTP {(int)response.StatusCode}",
                    apiKey);
                await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Firecrawl, "Scrape", userId, projectId, jobId, 0, 0, 0m, false, (int)sw.ElapsedMilliseconds, err, _logger);
                return new ScrapeResult(false, null, null, (int)response.StatusCode, (int)sw.ElapsedMilliseconds, err);
            }

            string? html = null;
            string? markdown = null;
            int? statusCode = (int)response.StatusCode;

            using (var doc = JsonDocument.Parse(raw))
            {
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("html", out var h) && h.ValueKind == JsonValueKind.String)
                        html = h.GetString();
                    if (data.TryGetProperty("markdown", out var m) && m.ValueKind == JsonValueKind.String)
                        markdown = m.GetString();
                    if (data.TryGetProperty("metadata", out var meta) &&
                        meta.ValueKind == JsonValueKind.Object &&
                        meta.TryGetProperty("statusCode", out var sc) &&
                        sc.TryGetInt32(out var metaCode))
                    {
                        statusCode = metaCode;
                    }
                }
            }

            await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Firecrawl, "Scrape", userId, projectId, jobId, 0, 0, 1m, true, (int)sw.ElapsedMilliseconds, null, _logger);
            return new ScrapeResult(true, html, markdown, statusCode, (int)sw.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var err = GeminiProvider.SanitizeError(ex.Message, apiKey);
            await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Firecrawl, "Scrape", userId, projectId, jobId, 0, 0, 0m, false, (int)sw.ElapsedMilliseconds, err, _logger);
            return new ScrapeResult(false, null, null, null, (int)sw.ElapsedMilliseconds, err);
        }
    }

    public async Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "API key is empty.");

        var payload = new JsonObject
        {
            ["url"] = "https://example.com",
            ["formats"] = new JsonArray("markdown")
        };

        try
        {
            var client = _httpClientFactory.CreateClient(FirecrawlSearchProvider.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return (true, null);

            var raw = await response.Content.ReadAsStringAsync(ct);
            var err = GeminiProvider.ExtractApiErrorMessage(raw) ?? $"HTTP {(int)response.StatusCode}";
            return (false, GeminiProvider.SanitizeError(err, apiKey));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, GeminiProvider.SanitizeError(ex.Message, apiKey));
        }
    }
}
