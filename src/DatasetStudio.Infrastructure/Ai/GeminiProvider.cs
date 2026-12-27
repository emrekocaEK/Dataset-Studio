using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Ai;

public sealed class GeminiProvider : IAiExtractionProvider
{
    public const string HttpClientName = "DatasetStudio.Gemini";
    public const string DefaultModel = "gemini-3.5-flash-lite";
    public const string ModelSettingKey = "Research:GeminiModel";
    private const int MaxContentLength = 30_000;
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICredentialStore _credentialStore;
    private readonly ISettingsStore _settingsStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<GeminiProvider> _logger;

    public GeminiProvider(
        IHttpClientFactory httpClientFactory,
        ICredentialStore credentialStore,
        ISettingsStore settingsStore,
        IServiceScopeFactory scopeFactory,
        ILogger<GeminiProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _credentialStore = credentialStore;
        _settingsStore = settingsStore;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<AiExtractionResult> ExtractRecordsAsync(
        string content,
        IReadOnlyList<ColumnDefinition> columns,
        AiExtractionContext context,
        CancellationToken ct = default)
    {
        if (columns.Count == 0)
            return new AiExtractionResult(true, [], 0, 0, null);

        var apiKey = await _credentialStore.GetKeyAsync(context.UserId, ProviderKind.Gemini, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiExtractionResult(false, [], 0, 0, "Gemini API key is not configured.", ErrorCodes.ProviderNotConfigured);

        var model = await GetModelAsync(context.UserId, ct);
        var truncated = content.Length > MaxContentLength ? content[..MaxContentLength] : content;

        var properties = new JsonObject();
        foreach (var col in columns)
        {
            var propObj = new JsonObject
            {
                ["type"] = "STRING",
                ["nullable"] = true
            };
            var descParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(col.DisplayName) && !string.Equals(col.DisplayName, col.Name, StringComparison.OrdinalIgnoreCase))
                descParts.Add(col.DisplayName);
            if (!string.IsNullOrWhiteSpace(col.Description))
                descParts.Add(col.Description);
            if (col.AllowedValues.Count > 0)
                descParts.Add($"Allowed values: {string.Join(", ", col.AllowedValues)}");
            descParts.Add($"Type: {col.DataType}");
            propObj["description"] = string.Join(". ", descParts);

            properties[col.Name] = propObj;
        }

        var responseSchema = new JsonObject
        {
            ["type"] = "ARRAY",
            ["items"] = new JsonObject
            {
                ["type"] = "OBJECT",
                ["properties"] = properties
            }
        };

        var promptSb = new StringBuilder();
        promptSb.AppendLine("Extract all structured records from the provided source content matching the requested schema.");
        if (!string.IsNullOrWhiteSpace(context.Topic))
            promptSb.AppendLine($"Topic: {context.Topic}");
        if (!string.IsNullOrWhiteSpace(context.SourceUrl))
            promptSb.AppendLine($"Source URL: {context.SourceUrl}");
        promptSb.AppendLine("Rules:");
        promptSb.AppendLine("- Return only factual values explicitly supported by the source text.");
        promptSb.AppendLine("- Return null for missing fields. Do not fabricate values.");
        promptSb.AppendLine("- If no relevant records are found, return an empty JSON array [].");
        promptSb.AppendLine();
        promptSb.AppendLine("Source Content:");
        promptSb.Append(truncated);

        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = promptSb.ToString() }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = responseSchema,
                ["temperature"] = 0.1
            }
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var (ok, text, inputTokens, outputTokens, error) = await CallGenerateContentAsync(
                _httpClientFactory, HttpClientName, model, apiKey, body, ct);
            sw.Stop();

            await LogApiUsageAsync(
                _scopeFactory,
                ProviderKind.Gemini,
                "ExtractRecords",
                context.UserId,
                context.ProjectId,
                context.JobId,
                inputTokens,
                outputTokens,
                0m,
                ok,
                (int)sw.ElapsedMilliseconds,
                error,
                _logger);

            if (!ok || string.IsNullOrWhiteSpace(text))
                return new AiExtractionResult(false, [], inputTokens, outputTokens, error ?? "Empty response from Gemini.", ErrorCodes.ExternalError);

            var records = ParseRecordsJson(text, columns);
            return new AiExtractionResult(true, records, inputTokens, outputTokens, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var safeError = SanitizeError(ex.Message, apiKey);
            await LogApiUsageAsync(
                _scopeFactory,
                ProviderKind.Gemini,
                "ExtractRecords",
                context.UserId,
                context.ProjectId,
                context.JobId,
                0,
                0,
                0m,
                false,
                (int)sw.ElapsedMilliseconds,
                safeError,
                _logger);
            return new AiExtractionResult(false, [], 0, 0, safeError, ErrorCodes.ExternalError);
        }
    }

    public async Task<AiExtractionResult> ExtractAutoSchemaRecordsAsync(
        string content,
        AiExtractionContext context,
        CancellationToken ct = default)
    {
        var apiKey = await _credentialStore.GetKeyAsync(context.UserId, ProviderKind.Gemini, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiExtractionResult(false, [], 0, 0, "Gemini API key is not configured.", ErrorCodes.ProviderNotConfigured);

        if (string.IsNullOrWhiteSpace(content))
            return new AiExtractionResult(true, [], 0, 0, null);

        var model = await GetModelAsync(context.UserId, ct);
        var truncated = content.Length > MaxContentLength ? content[..MaxContentLength] : content;

        var promptSb = new StringBuilder();
        promptSb.AppendLine("You are a data extraction engine. Extract factual, tabular structured records relevant to the topic from the source content below.");
        promptSb.AppendLine("Automatically choose clean, consistent lowercase snake_case attribute names (max 20 columns).");
        if (!string.IsNullOrWhiteSpace(context.Topic))
            promptSb.AppendLine($"Topic: {context.Topic}");
        if (!string.IsNullOrWhiteSpace(context.SourceUrl))
            promptSb.AppendLine($"Source URL: {context.SourceUrl}");
        promptSb.AppendLine("Rules:");
        promptSb.AppendLine("- Return a JSON array of flat JSON objects: [{\"field_a\": \"value\", \"field_b\": \"value\"}].");
        promptSb.AppendLine("- Values must be strings, numbers, booleans, or null. Do not nest objects.");
        promptSb.AppendLine("- Return ONLY factual values explicitly present in the content.");
        promptSb.AppendLine("- If the page contains NO real data records (e.g. login page, homepage marketing, navigation menu, cookie banner), return [].");
        promptSb.AppendLine();
        promptSb.AppendLine("Source Content:");
        promptSb.Append(truncated);

        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = promptSb.ToString() }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["temperature"] = 0.1
            }
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var (ok, text, inputTokens, outputTokens, error) = await CallGenerateContentAsync(
                _httpClientFactory, HttpClientName, model, apiKey, body, ct);
            sw.Stop();

            await LogApiUsageAsync(
                _scopeFactory, ProviderKind.Gemini, "ExtractAutoSchema",
                context.UserId, context.ProjectId, context.JobId,
                inputTokens, outputTokens, 0m, ok, (int)sw.ElapsedMilliseconds, error, _logger);

            if (!ok || string.IsNullOrWhiteSpace(text))
                return new AiExtractionResult(false, [], inputTokens, outputTokens, error ?? "Empty response from Gemini.", ErrorCodes.ExternalError);

            var records = ParseDynamicRecordsJson(text);
            return new AiExtractionResult(true, records, inputTokens, outputTokens, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var safeError = SanitizeError(ex.Message, apiKey);
            await LogApiUsageAsync(
                _scopeFactory, ProviderKind.Gemini, "ExtractAutoSchema",
                context.UserId, context.ProjectId, context.JobId,
                0, 0, 0m, false, (int)sw.ElapsedMilliseconds, safeError, _logger);
            return new AiExtractionResult(false, [], 0, 0, safeError, ErrorCodes.ExternalError);
        }
    }

    public async Task<IReadOnlyList<string>> ExpandDatasetQueriesAsync(
        string topic,
        Guid userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return [];

        var apiKey = await _credentialStore.GetKeyAsync(userId, ProviderKind.Gemini, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return [];

        var model = await GetModelAsync(userId, ct);
        var prompt = $"Given the dataset research topic \"{topic.Trim()}\", return a JSON array of 3 to 4 short English search phrases (2-3 words each) ideal for finding open tabular CSV/Parquet datasets on Hugging Face and GitHub. Example: for \"Kanser verilerinin toplanması\" return [\"breast cancer\", \"lung cancer\", \"cancer clinical\", \"oncology dataset\"]. Return ONLY the JSON array of strings.";

        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = prompt }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["temperature"] = 0.1
            }
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        var sw = Stopwatch.StartNew();

        try
        {
            var (ok, text, inputTokens, outputTokens, error) = await CallGenerateContentAsync(
                _httpClientFactory, HttpClientName, model, apiKey, body, timeoutCts.Token);
            sw.Stop();

            await LogApiUsageAsync(
                _scopeFactory, ProviderKind.Gemini, "ExpandQueries",
                userId, null, null, inputTokens, outputTokens, 0m, ok, (int)sw.ElapsedMilliseconds, error, _logger);

            if (!ok || string.IsNullOrWhiteSpace(text))
                return [];

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            return doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ExpandDatasetQueriesAsync failed for topic '{Topic}'.", topic);
            return [];
        }
    }

    public async Task<Dictionary<string, string>?> MapHeadersAsync(
        IReadOnlyList<string> sourceHeaders,
        IReadOnlyList<ColumnDefinition> targetColumns,
        AiExtractionContext context,
        CancellationToken ct = default)
    {
        if (sourceHeaders.Count == 0 || targetColumns.Count == 0)
            return null;

        var apiKey = await _credentialStore.GetKeyAsync(context.UserId, ProviderKind.Gemini, ct);
        if (string.IsNullOrWhiteSpace(apiKey))
            return null;

        var model = await GetModelAsync(context.UserId, ct);

        var promptSb = new StringBuilder();
        promptSb.AppendLine("Map each source table header to the best matching target schema column name.");
        promptSb.AppendLine("Only include headers that clearly correspond to a target column. Return an empty array if none match.");
        promptSb.AppendLine($"Source headers: {JsonSerializer.Serialize(sourceHeaders)}");
        promptSb.AppendLine("Target columns:");
        foreach (var col in targetColumns)
        {
            promptSb.AppendLine($"- {col.Name} (display: {col.DisplayName}, type: {col.DataType}, desc: {col.Description})");
        }

        var responseSchema = new JsonObject
        {
            ["type"] = "ARRAY",
            ["items"] = new JsonObject
            {
                ["type"] = "OBJECT",
                ["properties"] = new JsonObject
                {
                    ["sourceHeader"] = new JsonObject { ["type"] = "STRING" },
                    ["targetColumn"] = new JsonObject { ["type"] = "STRING" }
                },
                ["required"] = new JsonArray("sourceHeader", "targetColumn")
            }
        };

        var body = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = promptSb.ToString() }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = responseSchema,
                ["temperature"] = 0.0
            }
        };

        var sw = Stopwatch.StartNew();
        try
        {
            var (ok, text, inputTokens, outputTokens, error) = await CallGenerateContentAsync(
                _httpClientFactory, HttpClientName, model, apiKey, body, ct);
            sw.Stop();

            await LogApiUsageAsync(
                _scopeFactory,
                ProviderKind.Gemini,
                "MapHeaders",
                context.UserId,
                context.ProjectId,
                context.JobId,
                inputTokens,
                outputTokens,
                0m,
                ok,
                (int)sw.ElapsedMilliseconds,
                error,
                _logger);

            if (!ok || string.IsNullOrWhiteSpace(text))
                return null;

            var validSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in sourceHeaders)
                validSources.TryAdd(h, h);

            var validTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in targetColumns)
                validTargets.TryAdd(c.Name, c.Name);

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    var src = item.TryGetProperty("sourceHeader", out var sEl) ? sEl.GetString() : null;
                    var tgt = item.TryGetProperty("targetColumn", out var tEl) ? tEl.GetString() : null;

                    if (!string.IsNullOrWhiteSpace(src) &&
                        !string.IsNullOrWhiteSpace(tgt) &&
                        validSources.TryGetValue(src.Trim(), out var canonicalSrc) &&
                        validTargets.TryGetValue(tgt.Trim(), out var canonicalTgt))
                    {
                        result[canonicalSrc] = canonicalTgt;
                    }
                }
            }

            return result.Count > 0 ? result : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            await LogApiUsageAsync(
                _scopeFactory,
                ProviderKind.Gemini,
                "MapHeaders",
                context.UserId,
                context.ProjectId,
                context.JobId,
                0,
                0,
                0m,
                false,
                (int)sw.ElapsedMilliseconds,
                SanitizeError(ex.Message, apiKey),
                _logger);
            return null;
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
            var (ok, _, _, _, error) = await CallGenerateContentAsync(
                _httpClientFactory, HttpClientName, model, apiKey.Trim(), body, ct);
            return (ok, ok ? null : error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, SanitizeError(ex.Message, apiKey));
        }
    }

    private async Task<string> GetModelAsync(Guid? userId, CancellationToken ct)
    {
        try
        {
            if (userId.HasValue && userId.Value != Guid.Empty)
            {
                var userConfigured = await _settingsStore.GetAsync(ModelSettingKey, userId.Value, ct);
                if (!string.IsNullOrWhiteSpace(userConfigured))
                    return userConfigured.Trim();
            }

            var globalConfigured = await _settingsStore.GetAsync(ModelSettingKey, null, ct);
            return string.IsNullOrWhiteSpace(globalConfigured) ? DefaultModel : globalConfigured.Trim();
        }
        catch
        {
            return DefaultModel;
        }
    }

    private static List<Dictionary<string, string?>> ParseDynamicRecordsJson(string jsonText)
    {
        var result = new List<Dictionary<string, string?>>();
        using var doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var prop in item.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    _ => prop.Value.GetRawText()
                };
            }

            if (!RecordData.IsEmptyRecord(dict))
                result.Add(dict);
        }

        return result;
    }

    private static List<Dictionary<string, string?>> ParseRecordsJson(string jsonText, IReadOnlyList<ColumnDefinition> columns)
    {
        var result = new List<Dictionary<string, string?>>();
        var colMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
            colMap.TryAdd(col.Name, col.Name);

        using var doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var col in columns)
                dict[col.Name] = null;

            foreach (var prop in item.EnumerateObject())
            {
                if (!colMap.TryGetValue(prop.Name, out var canonicalName))
                    continue;

                dict[canonicalName] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    _ => prop.Value.GetRawText()
                };
            }

            if (!RecordData.IsEmptyRecord(dict))
                result.Add(dict);
        }

        return result;
    }

    internal static async Task<(bool Ok, string? Text, int InputTokens, int OutputTokens, string? Error)> CallGenerateContentAsync(
        IHttpClientFactory httpClientFactory,
        string clientName,
        string model,
        string apiKey,
        JsonObject body,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(clientName);
        var url = $"{BaseUrl}/{Uri.EscapeDataString(model)}:generateContent";

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

        using var response = await client.SendAsync(request, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            var errMsg = ExtractApiErrorMessage(raw) ?? $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim();
            return (false, null, 0, 0, SanitizeError(errMsg, apiKey));
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var inputTokens = 0;
        var outputTokens = 0;
        if (root.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var ptc) && ptc.TryGetInt32(out var pt))
                inputTokens = pt;
            if (usage.TryGetProperty("candidatesTokenCount", out var ctc) && ctc.TryGetInt32(out var ot))
                outputTokens = ot;
        }

        string? text = null;
        if (root.TryGetProperty("candidates", out var candidates) &&
            candidates.ValueKind == JsonValueKind.Array &&
            candidates.GetArrayLength() > 0)
        {
            var first = candidates[0];
            if (first.TryGetProperty("content", out var contentEl) &&
                contentEl.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                        sb.Append(tEl.GetString());
                }
                text = sb.ToString();
            }
        }

        return (true, text, inputTokens, outputTokens, null);
    }

    internal static async Task LogApiUsageAsync(
        IServiceScopeFactory scopeFactory,
        ProviderKind provider,
        string operation,
        Guid? userId,
        Guid? projectId,
        Guid? jobId,
        int inputTokens,
        int outputTokens,
        decimal credits,
        bool success,
        int durationMs,
        string? error,
        ILogger logger)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetService<IApiUsageRepository>();
            var uow = scope.ServiceProvider.GetService<IUnitOfWork>();
            if (repo is null || uow is null)
                return;

            await repo.AddAsync(new ApiUsage
            {
                Provider = provider,
                Operation = operation,
                UserId = userId,
                ProjectId = projectId,
                JobId = jobId,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                Credits = credits,
                Success = success,
                DurationMs = durationMs,
                Error = error is null ? null : (error.Length > 500 ? error[..500] : error),
                Timestamp = DateTimeOffset.UtcNow
            });
            await uow.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to persist ApiUsage record for {Provider}/{Operation}.", provider, operation);
        }
    }

    internal static string? ExtractApiErrorMessage(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String)
                    return err.GetString();
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString();
            }
            if (doc.RootElement.TryGetProperty("message", out var topMsg) && topMsg.ValueKind == JsonValueKind.String)
                return topMsg.GetString();
        }
        catch (JsonException)
        {
        }

        return rawJson.Length > 200 ? rawJson[..200] : rawJson;
    }

    internal static string SanitizeError(string message, string? apiKey)
    {
        if (string.IsNullOrEmpty(message))
            return "External provider error.";

        var sanitized = message;
        if (!string.IsNullOrWhiteSpace(apiKey))
            sanitized = sanitized.Replace(apiKey.Trim(), "[REDACTED]", StringComparison.Ordinal);

        return sanitized.Length > 400 ? sanitized[..400] : sanitized;
    }
}
