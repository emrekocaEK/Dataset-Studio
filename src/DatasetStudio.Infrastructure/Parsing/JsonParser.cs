using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class JsonParser : IDocumentParser
{
    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Json;

    public static bool IsHuggingFacePreviewEndpoint(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        return url.Contains("datasets-server.huggingface.co/rows", StringComparison.OrdinalIgnoreCase)
               || url.Contains("datasets-server.huggingface.co/first-rows", StringComparison.OrdinalIgnoreCase);
    }

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Json };
        if (content.Length == 0)
            return doc;

        var text = HtmlParser.DecodeUtf8(content);
        if (string.IsNullOrWhiteSpace(text))
            return doc;

        try
        {
            using var json = JsonDocument.Parse(text);
            var dicts = ExtractRowDictionaries(json.RootElement);
            var table = BuildTable(dicts);
            if (table is not null)
                doc.Tables.Add(table);
        }
        catch (JsonException)
        {
            doc.Text = text;
        }

        return doc;
    }

    internal static List<Dictionary<string, string?>> ExtractRowDictionaries(JsonElement root)
    {
        var rows = new List<Dictionary<string, string?>>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            AddArrayRows(root, rows);
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            // Hugging Face Datasets Server /rows response: { "rows": [ { "row_idx": 0, "row": { ... } } ] }
            if (root.TryGetProperty("rows", out var hfRows) && hfRows.ValueKind == JsonValueKind.Array)
            {
                var unwrapped = new List<Dictionary<string, string?>>();
                foreach (var entry in hfRows.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object &&
                        entry.TryGetProperty("row", out var innerRow) &&
                        innerRow.ValueKind == JsonValueKind.Object)
                    {
                        var flat = new Dictionary<string, string?>(StringComparer.Ordinal);
                        FlattenElement(innerRow, string.Empty, flat);
                        if (flat.Count > 0)
                            unwrapped.Add(flat);
                    }
                }
                if (unwrapped.Count > 0)
                {
                    rows.AddRange(unwrapped);
                    return rows;
                }
            }

            JsonElement? firstObjArray = null;
            JsonElement? firstAnyArray = null;

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    firstAnyArray ??= prop.Value;
                    if (firstObjArray is null && prop.Value.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object))
                    {
                        firstObjArray = prop.Value;
                        break;
                    }
                }
            }

            var chosen = firstObjArray ?? firstAnyArray;
            if (chosen.HasValue)
            {
                AddArrayRows(chosen.Value, rows);
            }
            else
            {
                var flat = new Dictionary<string, string?>(StringComparer.Ordinal);
                FlattenElement(root, string.Empty, flat);
                if (flat.Count > 0)
                    rows.Add(flat);
            }
        }

        return rows;
    }

    private static void AddArrayRows(JsonElement array, List<Dictionary<string, string?>> rows)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                var flat = new Dictionary<string, string?>(StringComparer.Ordinal);
                FlattenElement(item, string.Empty, flat);
                rows.Add(flat);
            }
            else if (item.ValueKind != JsonValueKind.Null && item.ValueKind != JsonValueKind.Undefined)
            {
                rows.Add(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["value"] = ScalarToString(item)
                });
            }
        }
    }

    internal static void FlattenElement(JsonElement element, string prefix, Dictionary<string, string?> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        FlattenElement(prop.Value, key, target);
                    }
                    else
                    {
                        target[key] = ScalarToString(prop.Value);
                    }
                }
                break;

            default:
                if (!string.IsNullOrEmpty(prefix))
                    target[prefix] = ScalarToString(element);
                break;
        }
    }

    internal static string? ScalarToString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.Array => FormatArray(element),
            _ => element.GetRawText()
        };
    }

    private static string? FormatArray(JsonElement array)
    {
        var items = array.EnumerateArray().ToList();
        if (items.Count == 0)
            return null;

        if (items.All(i => i.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
        {
            var parts = items
                .Select(ScalarToString)
                .Where(s => !string.IsNullOrWhiteSpace(s));
            return string.Join(", ", parts);
        }

        return array.GetRawText();
    }

    internal static ParsedTable? BuildTable(List<Dictionary<string, string?>> rows)
    {
        if (rows.Count == 0)
            return null;

        var headerSet = new HashSet<string>(StringComparer.Ordinal);
        var headers = new List<string>();
        foreach (var row in rows)
        {
            foreach (var key in row.Keys)
            {
                if (headerSet.Add(key))
                    headers.Add(key);
            }
        }

        if (headers.Count == 0)
            return null;

        var table = new ParsedTable { Headers = headers };
        foreach (var row in rows)
        {
            var values = new List<string?>(headers.Count);
            var hasValue = false;
            foreach (var header in headers)
            {
                var val = row.TryGetValue(header, out var v) ? v : null;
                if (!string.IsNullOrWhiteSpace(val))
                    hasValue = true;
                values.Add(val);
            }

            if (hasValue)
                table.Rows.Add(values);
        }

        return table;
    }
}
