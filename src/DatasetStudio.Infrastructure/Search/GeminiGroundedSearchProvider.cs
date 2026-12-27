using System.Diagnostics;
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

public sealed class GeminiGroundedSearchProvider : ISearchProvider
{
    public const string RedirectClientName = "DatasetStudio.RedirectResolver";
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICredentialStore _credentialStore;
    private readonly ISettingsStore _settingsStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<GeminiGroundedSearchProvider> _logger;

    public ProviderKind Kind => ProviderKind.Gemini;

    public GeminiGroundedSearchProvider(
        IHttpClientFactory httpClientFactory,
        ICredentialStore credentialStore,
        ISettingsStore settingsStore,
        IServiceScopeFactory scopeFactory,
        ILogger<GeminiGroundedSearchProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credentialStore = credentialStore;
        _settingsStore = settingsStore;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<SearchResult> SearchAsync(string query, int maxResults, SearchContext context, CancellationToken ct = default)
    {
        var apiKey = await _credentialStore.GetKeyAsync(context.UserId, ProviderKind.Gemini, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return new SearchResult(false, [], Kind, "Gemini API key is not configured.", ErrorCodes.ProviderNotConfigured);

        var model = await GetModelAsync(context.UserId, ct);
        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = $"Find authoritative web sources (tables, datasets, CSV/JSON/HTML pages) for: {query}" }
                    }
                }
            },
            ["tools"] = new JsonArray
            {
                new JsonObject { ["google_search"] = new JsonObject() }
            }
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var client = _httpClientFactory.CreateClient(GeminiProvider.HttpClientName);
            var url = $"{BaseUrl}/{Uri.EscapeDataString(model)}:generateContent";

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

            using var response = await client.SendAsync(request, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            sw.Stop();

            if (!response.IsSuccessStatusCode)
            {
                var err = GeminiProvider.SanitizeError(
                    GeminiProvider.ExtractApiErrorMessage(raw) ?? $"HTTP {(int)response.StatusCode}",
                    apiKey);
                await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Gemini, "GroundedSearch", context.UserId, context.ProjectId, context.JobId, 0, 0, 0m, false, (int)sw.ElapsedMilliseconds, err, _logger);
                return new SearchResult(false, [], Kind, err, ErrorCodes.ExternalError);
            }

            var inputTokens = 0;
            var outputTokens = 0;
            var rawChunks = new List<(string Uri, string Title)>();

            using (var doc = JsonDocument.Parse(raw))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("usageMetadata", out var usage))
                {
                    if (usage.TryGetProperty("promptTokenCount", out var ptc) && ptc.TryGetInt32(out var pt))
                        inputTokens = pt;
                    if (usage.TryGetProperty("candidatesTokenCount", out var ctc) && ctc.TryGetInt32(out var ot))
                        outputTokens = ot;
                }

                if (root.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array &&
                    candidates.GetArrayLength() > 0 &&
                    candidates[0].TryGetProperty("groundingMetadata", out var gm) &&
                    gm.TryGetProperty("groundingChunks", out var chunks) &&
                    chunks.ValueKind == JsonValueKind.Array)
                {
                    foreach (var chunk in chunks.EnumerateArray())
                    {
                        if (chunk.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
                        {
                            var uri = web.TryGetProperty("uri", out var u) ? u.GetString() : null;
                            var title = web.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                            if (!string.IsNullOrWhiteSpace(uri))
                                rawChunks.Add((uri.Trim(), title.Trim()));
                        }
                    }
                }
            }

            var hits = new List<SearchHit>();
            var limit = Math.Clamp(maxResults, 1, 25);
            for (var i = 0; i < rawChunks.Count && hits.Count < limit; i++)
            {
                var (chunkUri, title) = rawChunks[i];
                var resolvedUrl = await ResolveRedirectAsync(chunkUri, ct);
                hits.Add(new SearchHit(resolvedUrl, title, string.Empty, Math.Max(0.1, 1.0 - (i * 0.04)), Kind));
            }

            await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Gemini, "GroundedSearch", context.UserId, context.ProjectId, context.JobId, inputTokens, outputTokens, 0m, true, (int)sw.ElapsedMilliseconds, null, _logger);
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
            await GeminiProvider.LogApiUsageAsync(_scopeFactory, ProviderKind.Gemini, "GroundedSearch", context.UserId, context.ProjectId, context.JobId, 0, 0, 0m, false, (int)sw.ElapsedMilliseconds, err, _logger);
            return new SearchResult(false, [], Kind, err, ErrorCodes.ExternalError);
        }
    }

    public async Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "API key is empty.");

        var model = await GetModelAsync(null, ct);
        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = "Reply OK" }
                    }
                }
            }
        };

        try
        {
            var (ok, _, _, _, error) = await GeminiProvider.CallGenerateContentAsync(
                _httpClientFactory, GeminiProvider.HttpClientName, model, apiKey.Trim(), body, ct);
            return (ok, ok ? null : error);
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

    private async Task<string> ResolveRedirectAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        // Only bother resolving grounding redirect URLs
        if (!uri.Host.Contains("grounding", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.Contains("vertexaisearch.cloud.google.com", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        try
        {
            var client = _httpClientFactory.CreateClient(RedirectClientName);
            using var headReq = new HttpRequestMessage(HttpMethod.Head, uri);
            using var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct);
            var finalHead = headResp.RequestMessage?.RequestUri?.AbsoluteUri;
            if (!string.IsNullOrWhiteSpace(finalHead) && !string.Equals(finalHead, url, StringComparison.OrdinalIgnoreCase))
                return finalHead;

            using var getReq = new HttpRequestMessage(HttpMethod.Get, uri);
            using var getResp = await client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, ct);
            return getResp.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return url;
        }
    }

    private async Task<string> GetModelAsync(Guid? userId, CancellationToken ct)
    {
        try
        {
            if (userId.HasValue && userId.Value != Guid.Empty)
            {
                var userConfigured = await _settingsStore.GetAsync(GeminiProvider.ModelSettingKey, userId.Value, ct);
                if (!string.IsNullOrWhiteSpace(userConfigured))
                    return userConfigured.Trim();
            }

            var configured = await _settingsStore.GetAsync(GeminiProvider.ModelSettingKey, null, ct);
            return string.IsNullOrWhiteSpace(configured) ? GeminiProvider.DefaultModel : configured.Trim();
        }
        catch
        {
            return GeminiProvider.DefaultModel;
        }
    }
}
