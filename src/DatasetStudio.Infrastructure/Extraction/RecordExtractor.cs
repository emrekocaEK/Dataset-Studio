using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Parsing;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Extraction;

public sealed class RecordExtractor : IRecordExtractor
{
    private const int MaxAiContentChars = 30_000;
    private const int MaxFallbackTextChars = 100_000;
    private const int MaxAutoColumns = 100;
    private const int MaxAiAutoColumns = 60;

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
        var results = new List<ExtractedRecord>();
        var autoExpand = columns.Count == 0 || context.Options.AutoSchema;
        var effectiveColumns = new List<ColumnDefinition>(columns);
        var newlyDiscovered = new List<ColumnDefinition>();
        var usedNames = new HashSet<string>(columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        var aiCtx = new AiExtractionContext(
            context.UserId,
            context.ProjectId,
            context.JobId,
            context.SourceUrl,
            context.Topic);

        // 1. Tables / structured rows (CSV, JSON, JSONL, XLSX, Parquet, HTML tables)
        if (document.Tables.Count > 0)
        {
            var extractorKind = document.Kind switch
            {
                DocumentKind.Csv => ExtractorKind.Csv,
                DocumentKind.Json => ExtractorKind.Json,
                DocumentKind.Jsonl => ExtractorKind.Jsonl,
                DocumentKind.Xlsx => ExtractorKind.Xlsx,
                DocumentKind.Parquet => ExtractorKind.Parquet,
                _ => ExtractorKind.HtmlTable
            };

            foreach (var table in document.Tables)
            {
                if (table.Headers.Count == 0 || table.Rows.Count == 0)
                    continue;

                // Skip small HTML layout/navigation tables when discovering schema automatically
                if (document.Kind == DocumentKind.Html && columns.Count == 0)
                {
                    var nonEmptyHeaders = table.Headers.Count(h => !string.IsNullOrWhiteSpace(h));
                    if (nonEmptyHeaders < 2 || table.Rows.Count < 2)
                        continue;
                }

                var mapping = effectiveColumns.Count > 0
                    ? SchemaMapper.Map(table.Headers, effectiveColumns)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (!autoExpand && effectiveColumns.Count > 0)
                {
                    var coverageThreshold = Math.Min(table.Headers.Count, effectiveColumns.Count);
                    if (context.Options.UseAiExtraction && coverageThreshold > 0 && mapping.Count * 2 < coverageThreshold)
                    {
                        try
                        {
                            var aiMapping = await _aiProvider.MapHeadersAsync(table.Headers, effectiveColumns, aiCtx, ct);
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
                }
                else if (autoExpand)
                {
                    for (var colIdx = 0; colIdx < table.Headers.Count && effectiveColumns.Count < MaxAutoColumns; colIdx++)
                    {
                        var header = table.Headers[colIdx];
                        if (string.IsNullOrWhiteSpace(header) || mapping.ContainsKey(header))
                            continue;

                        var samples = table.Rows
                            .Take(50)
                            .Select(r => colIdx < r.Count ? r[colIdx] : null);
                        var colName = ColumnNameSanitizer.ToIdentifier(header, usedNames);
                        var colDef = new ColumnDefinition
                        {
                            Name = colName,
                            DisplayName = ColumnNameSanitizer.ToDisplayName(header, colName),
                            DataType = ColumnTypeInferrer.InferType(samples)
                        };

                        effectiveColumns.Add(colDef);
                        newlyDiscovered.Add(colDef);
                        mapping[header] = colDef.Name;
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
                    foreach (var col in effectiveColumns)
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

                    AddIfNonEmpty(results, values, effectiveColumns, context.SourceUrl, extractorKind);
                }
            }
        }

        // 2. CSS Selector extraction
        var selectorCols = effectiveColumns.Where(c => !string.IsNullOrWhiteSpace(c.Selector)).ToList();
        if (!string.IsNullOrWhiteSpace(document.RawHtml) && selectorCols.Count > 0)
        {
            ExtractBySelectors(document.RawHtml, effectiveColumns, selectorCols, context, results);
        }

        // 3. JSON-LD extraction
        if (document.JsonLd.Count > 0)
        {
            ExtractJsonLd(document.JsonLd, effectiveColumns, newlyDiscovered, usedNames, autoExpand, context.SourceUrl, results);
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

                if (effectiveColumns.Count == 0)
                {
                    var aiAutoResult = await _aiProvider.ExtractAutoSchemaRecordsAsync(truncated, aiCtx, ct);
                    if (aiAutoResult.Success && aiAutoResult.Records.Count > 0)
                    {
                        var keyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var rawKeys = aiAutoResult.Records
                            .SelectMany(r => r.Keys)
                            .Where(k => !string.IsNullOrWhiteSpace(k))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(MaxAiAutoColumns)
                            .ToList();

                        foreach (var rawKey in rawKeys)
                        {
                            var colName = ColumnNameSanitizer.ToIdentifier(rawKey, usedNames);
                            var samples = aiAutoResult.Records
                                .Take(50)
                                .Select(r => r.TryGetValue(rawKey, out var v) ? v : null);
                            var colDef = new ColumnDefinition
                            {
                                Name = colName,
                                DisplayName = ColumnNameSanitizer.ToDisplayName(rawKey, colName),
                                DataType = ColumnTypeInferrer.InferType(samples)
                            };
                            effectiveColumns.Add(colDef);
                            newlyDiscovered.Add(colDef);
                            keyMap[rawKey] = colDef.Name;
                        }

                        foreach (var rec in aiAutoResult.Records)
                        {
                            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                            foreach (var col in effectiveColumns)
                                values[col.Name] = null;

                            foreach (var kv in rec)
                            {
                                if (keyMap.TryGetValue(kv.Key, out var targetCol) && !string.IsNullOrWhiteSpace(kv.Value))
                                    values[targetCol] = kv.Value.Trim();
                            }

                            AddIfNonEmpty(results, values, effectiveColumns, context.SourceUrl, ExtractorKind.Ai);
                        }
                    }
                    else if (aiAutoResult.ErrorCode != ErrorCodes.ProviderNotConfigured && !string.IsNullOrWhiteSpace(aiAutoResult.Error))
                    {
                        _logger.LogWarning("AI auto-schema extraction failed for {SourceUrl}: {Error}", context.SourceUrl, aiAutoResult.Error);
                    }
                }
                else
                {
                    var aiResult = await _aiProvider.ExtractRecordsAsync(truncated, effectiveColumns, aiCtx, ct);
                    if (aiResult.Success)
                    {
                        foreach (var rec in aiResult.Records)
                        {
                            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                            foreach (var col in effectiveColumns)
                            {
                                rec.TryGetValue(col.Name, out var v);
                                values[col.Name] = string.IsNullOrWhiteSpace(v) ? null : v.Trim();
                            }
                            AddIfNonEmpty(results, values, effectiveColumns, context.SourceUrl, ExtractorKind.Ai);
                        }
                    }
                    else if (aiResult.ErrorCode != ErrorCodes.ProviderNotConfigured && !string.IsNullOrWhiteSpace(aiResult.Error))
                    {
                        _logger.LogWarning("AI extraction failed for {SourceUrl}: {Error}", context.SourceUrl, aiResult.Error);
                    }
                }
            }
        }

        // 5. Structured "key: value | key: value" line extraction for PDF/Text documents
        if (results.Count == 0 && document.Kind is DocumentKind.Pdf or DocumentKind.Text &&
            !string.IsNullOrWhiteSpace(document.Text))
        {
            ExtractDelimitedKeyValueLines(document.Text, effectiveColumns, newlyDiscovered, usedNames, autoExpand, context.SourceUrl, document.Kind == DocumentKind.Pdf ? ExtractorKind.PdfText : ExtractorKind.Manual, results);
        }

        // 6. Non-AI fallback ONLY when user explicitly defined a manual schema with a content/text/body/description column
        if (results.Count == 0 && columns.Count > 0 && !string.IsNullOrWhiteSpace(document.Text))
        {
            var textCol = columns.FirstOrDefault(c =>
                c.DataType == ColumnDataType.Text && FallbackTextColumnNames.Contains(c.Name));

            if (textCol is not null)
            {
                var text = document.Text.Trim();
                if (text.Length > MaxFallbackTextChars)
                    text = text[..MaxFallbackTextChars];

                var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var col in effectiveColumns)
                    values[col.Name] = null;
                values[textCol.Name] = text;

                var kind = document.Kind == DocumentKind.Pdf ? ExtractorKind.PdfText : ExtractorKind.Manual;
                AddIfNonEmpty(results, values, effectiveColumns, context.SourceUrl, kind);
            }
        }

        if (newlyDiscovered.Count > 0 && results.Count > 0)
        {
            var discoveredCopy = newlyDiscovered.ToList();
            for (var i = 0; i < results.Count; i++)
            {
                results[i] = results[i] with { DiscoveredColumns = discoveredCopy };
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
        List<ColumnDefinition> effectiveColumns,
        List<ColumnDefinition> newlyDiscovered,
        HashSet<string> usedNames,
        bool autoExpand,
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
                    var mapping = effectiveColumns.Count > 0
                        ? SchemaMapper.Map(headers, effectiveColumns)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    if (autoExpand && dict.Count >= 2 && results.Count == 0)
                    {
                        foreach (var header in headers)
                        {
                            if (effectiveColumns.Count >= MaxAutoColumns || header.StartsWith('@') || mapping.ContainsKey(header))
                                continue;

                            var colName = ColumnNameSanitizer.ToIdentifier(header, usedNames);
                            var colDef = new ColumnDefinition
                            {
                                Name = colName,
                                DisplayName = ColumnNameSanitizer.ToDisplayName(header, colName),
                                DataType = ColumnTypeInferrer.InferType([dict[header]])
                            };
                            effectiveColumns.Add(colDef);
                            newlyDiscovered.Add(colDef);
                            mapping[header] = colDef.Name;
                        }
                    }

                    if (mapping.Count == 0)
                        continue;

                    var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var col in effectiveColumns)
                        values[col.Name] = null;

                    foreach (var map in mapping)
                    {
                        if (dict.TryGetValue(map.Key, out var val) && !string.IsNullOrWhiteSpace(val))
                            values[map.Value] = val.Trim();
                    }

                    AddIfNonEmpty(results, values, effectiveColumns, sourceUrl, ExtractorKind.JsonLd);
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

        if (element.ValueKind != JsonValueKind.Object)
            return;

        if (element.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array)
        {
            CollectJsonLdObjects(graph, output);
            return;
        }

        var flat = new Dictionary<string, string?>(StringComparer.Ordinal);
        JsonParser.FlattenElement(element, string.Empty, flat);
        if (flat.Count > 0)
            output.Add(flat);
    }

    private static void ExtractDelimitedKeyValueLines(
        string text,
        List<ColumnDefinition> effectiveColumns,
        List<ColumnDefinition> newlyDiscovered,
        HashSet<string> usedNames,
        bool autoExpand,
        string sourceUrl,
        ExtractorKind extractorKind,
        List<ExtractedRecord> results)
    {
        var parsedRows = new List<Dictionary<string, string?>>();
        var allKeys = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!rawLine.Contains('|', StringComparison.Ordinal) || !rawLine.Contains(':', StringComparison.Ordinal))
                continue;

            var pairs = rawLine.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in pairs)
            {
                var idx = pair.IndexOf(':');
                if (idx <= 0 || idx >= pair.Length - 1) continue;
                var k = pair[..idx].Trim();
                var v = pair[(idx + 1)..].Trim();
                if (k.Length == 0 || k.Length > 64 || v.Length == 0) continue;
                row[k] = v;
                if (seenKeys.Add(k)) allKeys.Add(k);
            }

            if (row.Count >= 2)
                parsedRows.Add(row);
        }

        if (parsedRows.Count == 0)
            return;

        var map = effectiveColumns.Count > 0
            ? SchemaMapper.Map(allKeys, effectiveColumns)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (autoExpand)
        {
            foreach (var k in allKeys)
            {
                if (effectiveColumns.Count >= MaxAutoColumns || map.ContainsKey(k)) continue;
                var colName = ColumnNameSanitizer.ToIdentifier(k, usedNames);
                var colDef = new ColumnDefinition
                {
                    Name = colName,
                    DisplayName = ColumnNameSanitizer.ToDisplayName(k, colName),
                    DataType = ColumnTypeInferrer.InferType(parsedRows.Select(r => r.TryGetValue(k, out var v) ? v : null))
                };
                effectiveColumns.Add(colDef);
                newlyDiscovered.Add(colDef);
                map[k] = colDef.Name;
            }
        }

        if (map.Count == 0)
            return;

        foreach (var row in parsedRows)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var col in effectiveColumns)
                values[col.Name] = null;
            foreach (var kv in map)
            {
                if (row.TryGetValue(kv.Key, out var val) && !string.IsNullOrWhiteSpace(val))
                    values[kv.Value] = val;
            }
            AddIfNonEmpty(results, values, effectiveColumns, sourceUrl, extractorKind);
        }
    }

    private static void AddIfNonEmpty(
        List<ExtractedRecord> results,
        Dictionary<string, string?> values,
        IReadOnlyList<ColumnDefinition> columns,
        string sourceUrl,
        ExtractorKind extractorKind)
    {
        // Only auto-fill source URL when there is actual extracted data (not on empty rows)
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
        if (!RecordData.IsEmptyRecord(coerced))
        {
            results.Add(new ExtractedRecord(coerced, extractorKind));
        }
    }
}
