using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Parsing;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Extraction;

public sealed class RecordExtractor : IRecordExtractor
{
    private const int MaxAiContentChars = 30_000;
    private const int MaxFallbackTextChars = 100_000;

    private static readonly HashSet<string> FallbackTextColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "content", "text", "body", "description"
    };

    private static readonly HashSet<string> SourceUrlColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "url", "source", "link", "source_url"
    };

    private readonly IAiExtractionProvider _aiProvider;
    private readonly ILogger<RecordExtractor> _logger;

    public RecordExtractor(IAiExtractionProvider aiProvider, ILogger<RecordExtractor> logger)
    {
        _aiProvider = aiProvider;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ExtractedRecord>> ExtractAsync(
        ParsedDocument document,
        IReadOnlyList<ColumnDefinition> columns,
        ExtractionContext context,
        CancellationToken ct = default)
    {
        if (columns.Count == 0)
            return [];

        var results = new List<ExtractedRecord>();
        var aiCtx = new AiExtractionContext(
            context.UserId,
            context.ProjectId,
            context.JobId,
            context.SourceUrl,
            context.Topic);

        // 1. Tables / structured rows
        if (document.Tables.Count > 0)
        {
            var extractorKind = document.Kind switch
            {
                DocumentKind.Csv => ExtractorKind.Csv,
                DocumentKind.Json => ExtractorKind.Json,
                DocumentKind.Jsonl => ExtractorKind.Jsonl,
                DocumentKind.Xlsx => ExtractorKind.Xlsx,
                _ => ExtractorKind.HtmlTable
            };

            foreach (var table in document.Tables)
            {
                if (table.Headers.Count == 0 || table.Rows.Count == 0)
                    continue;

                var mapping = SchemaMapper.Map(table.Headers, columns);
                var coverageThreshold = Math.Min(table.Headers.Count, columns.Count);
                if (context.Options.UseAiExtraction && coverageThreshold > 0 && mapping.Count * 2 < coverageThreshold)
                {
                    try
                    {
                        var aiMapping = await _aiProvider.MapHeadersAsync(table.Headers, columns, aiCtx, ct);
                        if (aiMapping is not null)
                        {
                            foreach (var kv in aiMapping)
                            {
                                if (!mapping.ContainsKey(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                                {
                                    mapping[kv.Key] = kv.Value;
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "AI header mapping failed for {SourceUrl}.", context.SourceUrl);
                    }
                }

                if (mapping.Count == 0)
                    continue;

                var headerIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < table.Headers.Count; i++)
                    headerIndex.TryAdd(table.Headers[i], i);

                foreach (var row in table.Rows)
                {
                    var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var col in columns)
                        values[col.Name] = null;

                    foreach (var map in mapping)
                    {
                        if (headerIndex.TryGetValue(map.Key, out var idx) && idx < row.Count)
                        {
                            var val = row[idx];
                            if (!string.IsNullOrWhiteSpace(val))
                                values[map.Value] = val.Trim();
                        }
                    }

                    AddIfNonEmpty(results, values, columns, context.SourceUrl, extractorKind);
                }
            }
        }

        // 2. CSS Selector extraction
        var selectorCols = columns.Where(c => !string.IsNullOrWhiteSpace(c.Selector)).ToList();
        if (!string.IsNullOrWhiteSpace(document.RawHtml) && selectorCols.Count > 0)
        {
            ExtractBySelectors(document.RawHtml, columns, selectorCols, context, results);
        }

        // 3. JSON-LD extraction
        if (document.JsonLd.Count > 0)
        {
            ExtractJsonLd(document.JsonLd, columns, context.SourceUrl, results);
        }

        // 4. AI Extraction on unstructured content (when no records extracted yet)
        if (results.Count == 0 && context.Options.UseAiExtraction)
        {
            var sourceText = !string.IsNullOrWhiteSpace(context.MarkdownContent)
                ? context.MarkdownContent
                : document.Text;

            if (!string.IsNullOrWhiteSpace(sourceText))
            {
                var truncated = sourceText.Length > MaxAiContentChars
                    ? sourceText[..MaxAiContentChars]
                    : sourceText;

                var aiResult = await _aiProvider.ExtractRecordsAsync(truncated, columns, aiCtx, ct);
                if (aiResult.Success)
                {
                    foreach (var rec in aiResult.Records)
                    {
                        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                        foreach (var col in columns)
                        {
                            rec.TryGetValue(col.Name, out var v);
                            values[col.Name] = string.IsNullOrWhiteSpace(v) ? null : v.Trim();
                        }
                        AddIfNonEmpty(results, values, columns, context.SourceUrl, ExtractorKind.Ai);
                    }
                }
                else if (aiResult.ErrorCode != ErrorCodes.ProviderNotConfigured && !string.IsNullOrWhiteSpace(aiResult.Error))
                {
                    _logger.LogWarning("AI extraction failed for {SourceUrl}: {Error}", context.SourceUrl, aiResult.Error);
                }
            }
        }

        // 5. Non-AI fallback for unstructured text
        if (results.Count == 0 && !string.IsNullOrWhiteSpace(document.Text))
        {
            var textCol = columns.FirstOrDefault(c =>
                c.DataType == ColumnDataType.Text && FallbackTextColumnNames.Contains(c.Name));

            if (textCol is not null)
            {
                var text = document.Text.Trim();
                if (text.Length > MaxFallbackTextChars)
                    text = text[..MaxFallbackTextChars];

                var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var col in columns)
                    values[col.Name] = null;
                values[textCol.Name] = text;

                var kind = document.Kind == DocumentKind.Pdf ? ExtractorKind.PdfText : ExtractorKind.Manual;
                AddIfNonEmpty(results, values, columns, context.SourceUrl, kind);
            }
        }

        return results;
    }

    private void ExtractBySelectors(
        string rawHtml,
        IReadOnlyList<ColumnDefinition> allColumns,
        List<ColumnDefinition> selectorCols,
        ExtractionContext context,
        List<ExtractedRecord> results)
    {
        try
        {
            var parser = new AngleSharp.Html.Parser.HtmlParser();
            using var dom = parser.ParseDocument(rawHtml);

            var containerSelector = context.Options.RecordContainerSelector;
            if (!string.IsNullOrWhiteSpace(containerSelector))
            {
                foreach (var container in dom.QuerySelectorAll(containerSelector))
                {
                    var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var col in allColumns)
                        values[col.Name] = null;

                    foreach (var col in selectorCols)
                    {
                        var el = container.QuerySelector(col.Selector!);
                        var val = HtmlParser.CleanWhitespace(el?.TextContent);
                        if (!string.IsNullOrEmpty(val))
                            values[col.Name] = val;
                    }

                    AddIfNonEmpty(results, values, allColumns, context.SourceUrl, ExtractorKind.Selector);
                }
            }
            else
            {
                var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var col in allColumns)
                    values[col.Name] = null;

                foreach (var col in selectorCols)
                {
                    var el = dom.QuerySelector(col.Selector!);
                    var val = HtmlParser.CleanWhitespace(el?.TextContent);
                    if (!string.IsNullOrEmpty(val))
                        values[col.Name] = val;
                }

                AddIfNonEmpty(results, values, allColumns, context.SourceUrl, ExtractorKind.Selector);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CSS selector extraction failed for {SourceUrl}.", context.SourceUrl);
        }
    }

    private void ExtractJsonLd(
        List<string> jsonLdBlocks,
        IReadOnlyList<ColumnDefinition> columns,
        string sourceUrl,
        List<ExtractedRecord> results)
    {
        foreach (var raw in jsonLdBlocks)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var dicts = new List<Dictionary<string, string?>>();
                CollectJsonLdObjects(doc.RootElement, dicts);

                foreach (var dict in dicts)
                {
                    if (dict.Count == 0)
                        continue;

                    var headers = dict.Keys.ToList();
                    var mapping = SchemaMapper.Map(headers, columns);
                    if (mapping.Count == 0)
                        continue;

                    var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var col in columns)
                        values[col.Name] = null;

                    foreach (var map in mapping)
                    {
                        if (dict.TryGetValue(map.Key, out var val) && !string.IsNullOrWhiteSpace(val))
                            values[map.Value] = val.Trim();
                    }

                    AddIfNonEmpty(results, values, columns, sourceUrl, ExtractorKind.JsonLd);
                }
            }
            catch (JsonException)
            {
                // Ignore malformed JSON-LD block
            }
        }
    }

    private static void CollectJsonLdObjects(JsonElement element, List<Dictionary<string, string?>> output)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectJsonLdObjects(item, output);
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array)
            {
                CollectJsonLdObjects(graph, output);
                return;
            }

            var flat = new Dictionary<string, string?>(StringComparer.Ordinal);
            JsonParser.FlattenElement(element, string.Empty, flat);
            output.Add(flat);
        }
    }

    private static void AddIfNonEmpty(
        List<ExtractedRecord> results,
        Dictionary<string, string?> values,
        IReadOnlyList<ColumnDefinition> columns,
        string sourceUrl,
        ExtractorKind extractorKind)
    {
        if (RecordData.IsEmptyRecord(values))
            return;

        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            foreach (var col in columns)
            {
                if (col.DataType == ColumnDataType.Url &&
                    SourceUrlColumnNames.Contains(col.Name) &&
                    (!values.TryGetValue(col.Name, out var existing) || string.IsNullOrWhiteSpace(existing)))
                {
                    values[col.Name] = sourceUrl;
                }
            }
        }

        var coerced = ValueCoercer.CoerceRecord(values, columns);
        if (RecordData.IsEmptyRecord(coerced))
            return;

        results.Add(new ExtractedRecord(coerced, extractorKind));
    }
}
