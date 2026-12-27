using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class FirecrawlSearchProvider : ISearchProvider
{
    public const string HttpClientName = "DatasetStudio.Firecrawl";
    private const string Endpoint = "https://api.firecrawl.dev/v2/search";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICredentialStore _credentialStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FirecrawlSearchProvider> _logger;

    public ProviderKind Kind => ProviderKind.Firecrawl;

    public FirecrawlSearchProvider(
        IHttpClientFactory httpClientFactory,
        ICredentialStore credentialStore,
        IServiceScopeFactory scopeFactory,
        ILogger<FirecrawlSearchProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credentialStore = credentialStore;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<SearchResult> SearchAsync(string query, int maxResults, SearchContext context, CancellationToken ct = default)
    {
        var apiKey = await _credentialStore.GetKeyAsync(context.UserId, ProviderKind.Firecrawl, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return new SearchResult(false, [], Kind, "Firecrawl API key is not configured.", ErrorCodes.ProviderNotConfigured);

        var clampedMax = Math.Clamp(maxResults, 1, 20);
        var payload = new JsonObject
        {
            ["query"] = query,
            ["limit"] = clampedMax
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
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
                await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Firecrawl, "Search", context.UserId, context.ProjectId, context.JobId, 0, 0, 0m, false, (int)sw.ElapsedMilliseconds, err, _logger);
                return new SearchResult(false, [], Kind, err, ErrorCodes.ExternalError);
            }

            var hits = ParseHits(raw);
            await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Firecrawl, "Search", context.UserId, context.ProjectId, context.JobId, 0, 0, 1m, true, (int)sw.ElapsedMilliseconds, null, _logger);
            return new SearchResult(true, hits, Kind, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var err = GeminiProvider.SanitizeError(ex.Message, apiKey);
            await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Firecrawl, "Search", context.UserId, context.ProjectId, context.JobId, 0, 0, 0m, false, (int)sw.ElapsedMilliseconds, err, _logger);
            return new SearchResult(false, [], Kind, err, ErrorCodes.ExternalError);
        }
    }

    public async Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "API key is empty.");

        var payload = new JsonObject
        {
            ["query"] = "test",
            ["limit"] = 1
        };

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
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

    private List<SearchHit> ParseHits(string rawJson)
    {
        var hits = new List<SearchHit>();
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        JsonElement? array = null;
        if (root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("web", out var web) &&
                web.ValueKind == JsonValueKind.Array)
            {
                array = web;
            }
            else if (data.ValueKind == JsonValueKind.Array)
            {
                array = data;
            }
        }

        if (!array.HasValue)
            return hits;

        var idx = 0;
        foreach (var item in array.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(url))
                continue;

            var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            var snippet = item.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty
                : item.TryGetProperty("snippet", out var s) ? s.GetString() ?? string.Empty
                : string.Empty;
            var score = Math.Max(0.1, 1.0 - (idx * 0.05));
            idx++;

            hits.Add(new SearchHit(url.Trim(), title.Trim(), snippet.Trim(), score, Kind));
        }

        return hits;
    }
}
