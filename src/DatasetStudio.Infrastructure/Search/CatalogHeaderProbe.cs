using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Search;

internal static partial class CatalogHeaderProbe
{
    private const int ProbeBytes = 8192;

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static string? InferSplitFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (name is "train" || name.Contains("_train", StringComparison.Ordinal) || name.Contains("train_", StringComparison.Ordinal) || name.Contains("-train", StringComparison.Ordinal) || name.Contains("train-", StringComparison.Ordinal))
            return "train";
        if (name is "val" or "valid" or "validation" or "dev" || name.Contains("_val", StringComparison.Ordinal) || name.Contains("_valid", StringComparison.Ordinal) || name.Contains("validation", StringComparison.Ordinal))
            return "validation";
        if (name is "test" || name.Contains("_test", StringComparison.Ordinal) || name.Contains("test_", StringComparison.Ordinal) || name.Contains("-test", StringComparison.Ordinal) || name.Contains("test-", StringComparison.Ordinal))
            return "test";
        return null;
    }

    public static DocumentKind InferFormatFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return DocumentKind.Unknown;

        var lower = path.Split('?', '#')[0].ToLowerInvariant();
        if (lower.EndsWith(".parquet", StringComparison.Ordinal)) return DocumentKind.Parquet;
        if (lower.EndsWith(".csv", StringComparison.Ordinal) || lower.EndsWith(".tsv", StringComparison.Ordinal)) return DocumentKind.Csv;
        if (lower.EndsWith(".jsonl", StringComparison.Ordinal) || lower.EndsWith(".ndjson", StringComparison.Ordinal)) return DocumentKind.Jsonl;
        if (lower.EndsWith(".json", StringComparison.Ordinal)) return DocumentKind.Json;
        if (lower.EndsWith(".xlsx", StringComparison.Ordinal)) return DocumentKind.Xlsx;
        if (lower.EndsWith(".zip", StringComparison.Ordinal)) return DocumentKind.Zip;
        if (lower.EndsWith(".pdf", StringComparison.Ordinal)) return DocumentKind.Pdf;
        return DocumentKind.Unknown;
    }

    public static DatasetModality InferModality(IEnumerable<string> tags, IEnumerable<string> filePaths, IReadOnlyList<ColumnDefinition> columns)
    {
        var tagList = tags.Select(t => t.ToLowerInvariant()).ToList();
        var hasImageTag = tagList.Any(t => t.Contains("image", StringComparison.Ordinal) || t.Contains("vision", StringComparison.Ordinal) || t.Contains("mammogram", StringComparison.Ordinal));
        var hasTabularTag = tagList.Any(t => t.Contains("tabular", StringComparison.Ordinal));
        var hasTextTag = tagList.Any(t => t.Contains("modality:text", StringComparison.Ordinal) || t.Contains("nlp", StringComparison.Ordinal) || t.Contains("text-classification", StringComparison.Ordinal));

        var hasImageFiles = filePaths.Any(p =>
        {
            var l = p.ToLowerInvariant();
            return l.EndsWith(".jpg") || l.EndsWith(".jpeg") || l.EndsWith(".png") || l.EndsWith(".dcm") || l.EndsWith(".tiff");
        });
        var hasTabularFiles = filePaths.Any(p => InferFormatFromPath(p) is DocumentKind.Parquet or DocumentKind.Csv or DocumentKind.Xlsx or DocumentKind.Jsonl);

        if ((hasImageTag || hasImageFiles) && (hasTabularTag || hasTabularFiles || columns.Count >= 3))
            return DatasetModality.Multimodal;
        if (hasImageTag || (hasImageFiles && !hasTabularFiles))
            return DatasetModality.Image;
        if (hasTabularTag || hasTabularFiles || columns.Count >= 2)
            return DatasetModality.Tabular;
        if (hasTextTag)
            return DatasetModality.Text;
        return DatasetModality.Unknown;
    }

    public static string StripHtml(string? raw, int maxLen = 4000)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        var stripped = System.Net.WebUtility.HtmlDecode(HtmlTagRegex().Replace(raw, " "));
        var collapsed = WhitespaceRegex().Replace(stripped, " ").Trim();
        return collapsed.Length <= maxLen ? collapsed : collapsed[..maxLen].TrimEnd() + "...";
    }

    public static async Task<(List<ColumnDefinition> Columns, List<Dictionary<string, string?>> SampleRows)> ProbeTabularUrlAsync(
        HttpClient client,
        string url,
        DocumentKind format,
        CancellationToken ct)
    {
        if (format is not (DocumentKind.Csv or DocumentKind.Jsonl) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return ([], []);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return ([], []);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[ProbeBytes];
            var total = 0;
            while (total < ProbeBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, ProbeBytes - total), ct);
                if (read == 0)
                    break;
                total += read;
            }
            if (total == 0)
                return ([], []);

            var text = Encoding.UTF8.GetString(buffer, 0, total);
            // Drop last potentially truncated line if we hit the byte limit
            if (total == ProbeBytes)
            {
                var lastNl = text.LastIndexOf('\n');
                if (lastNl > 0)
                    text = text[..lastNl];
            }

            if (format == DocumentKind.Csv)
                return ProbeCsvText(text);

            return ProbeJsonlText(text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ([], []);
        }
    }

    private static (List<ColumnDefinition> Columns, List<Dictionary<string, string?>> SampleRows) ProbeCsvText(string text)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return ([], []);

        var delim = lines[0].Contains('\t') ? '\t' : lines[0].Count(c => c == ';') > lines[0].Count(c => c == ',') ? ';' : ',';
        var rawHeaders = SplitCsvLine(lines[0], delim);
        if (rawHeaders.Count == 0)
            return ([], []);

        var sampleRows = new List<Dictionary<string, string?>>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var colNames = rawHeaders.Select((h, idx) =>
            ColumnNameSanitizer.ToIdentifier(string.IsNullOrWhiteSpace(h) ? $"col_{idx + 1}" : h, usedNames)).ToList();

        var colSamples = Enumerable.Range(0, colNames.Count).Select(_ => new List<string?>()).ToList();

        foreach (var line in lines.Skip(1).Take(20))
        {
            var cells = SplitCsvLine(line, delim);
            var row = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (var i = 0; i < colNames.Count; i++)
            {
                var val = i < cells.Count && !string.IsNullOrWhiteSpace(cells[i]) ? cells[i].Trim() : null;
                row[colNames[i]] = val;
                colSamples[i].Add(val);
            }
            if (sampleRows.Count < 5)
                sampleRows.Add(row);
        }

        var cols = new List<ColumnDefinition>(colNames.Count);
        for (var i = 0; i < colNames.Count && i < 100; i++)
        {
            cols.Add(new ColumnDefinition
            {
                Name = colNames[i],
                DisplayName = ColumnNameSanitizer.ToDisplayName(rawHeaders[i], colNames[i]),
                DataType = ColumnTypeInferrer.InferType(colSamples[i])
            });
        }

        return (cols, sampleRows);
    }

    private static (List<ColumnDefinition> Columns, List<Dictionary<string, string?>> SampleRows) ProbeJsonlText(string text)
    {
        var sampleRows = new List<Dictionary<string, string?>>();
        var allKeys = new List<string>();
        var keySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Take(10))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    continue;
                var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (keySet.Add(prop.Name))
                        allKeys.Add(prop.Name);
                    row[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        JsonValueKind.String => prop.Value.GetString(),
                        _ => prop.Value.GetRawText()
                    };
                }
                if (sampleRows.Count < 5)
                    sampleRows.Add(row);
            }
            catch
            {
                // Ignore incomplete/malformed tail line
            }
        }

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cols = allKeys.Take(100).Select(k =>
        {
            var id = ColumnNameSanitizer.ToIdentifier(k, usedNames);
            return new ColumnDefinition
            {
                Name = id,
                DisplayName = ColumnNameSanitizer.ToDisplayName(k, id),
                DataType = ColumnTypeInferrer.InferType(sampleRows.Select(r => r.TryGetValue(k, out var v) ? v : null))
            };
        }).ToList();

        return (cols, sampleRows);
    }

    private static List<string> SplitCsvLine(string line, char delimiter)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == delimiter && !inQuotes)
            {
                result.Add(sb.ToString().Trim().TrimStart('\uFEFF'));
                sb.Clear();
            }
            else
            {
                sb.Append(ch);
            }
        }

        result.Add(sb.ToString().Trim().TrimStart('\uFEFF'));
        return result;
    }

    public static ColumnDataType MapHfDtype(string? dtype)
    {
        if (string.IsNullOrWhiteSpace(dtype))
            return ColumnDataType.Text;
        var l = dtype.ToLowerInvariant();
        if (l.Contains("int", StringComparison.Ordinal)) return ColumnDataType.Integer;
        if (l.Contains("float", StringComparison.Ordinal) || l.Contains("double", StringComparison.Ordinal) || l.Contains("decimal", StringComparison.Ordinal)) return ColumnDataType.Decimal;
        if (l.Contains("bool", StringComparison.Ordinal)) return ColumnDataType.Boolean;
        if (l.Contains("date", StringComparison.Ordinal) || l.Contains("time", StringComparison.Ordinal)) return ColumnDataType.Date;
        if (l.Contains("class", StringComparison.Ordinal)) return ColumnDataType.Category;
        return ColumnDataType.Text;
    }

    public static string? FormatBytesCompact(long? bytes)
    {
        if (bytes is null or <= 0) return null;
        double v = bytes.Value;
        string[] u = ["B", "KB", "MB", "GB"];
        var i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return $"{v.ToString("0.#", CultureInfo.InvariantCulture)} {u[i]}";
    }
}
