using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public sealed record ValidationSummary(
    int TotalInput,
    int AcceptedCount,
    int MalformedCount,
    int MissingCellCount,
    int InvalidTypeCellCount,
    IReadOnlyList<string> Warnings);

public static class DataQualityValidator
{
    public static bool IsMalformedRow(IReadOnlyDictionary<string, string?> values)
    {
        if (values.Count == 0)
            return true;

        var hasNonEmpty = false;
        var htmlBlobCount = 0;

        foreach (var kv in values)
        {
            var v = kv.Value;
            if (string.IsNullOrWhiteSpace(v))
                continue;

            hasNonEmpty = true;
            var trimmed = v.Trim();

            // Detect HTTP error HTML pages accidentally ingested as CSV/JSON cells
            if (trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                htmlBlobCount++;
            }

            // Detect binary corruption (multiple NUL/control bytes)
            if (trimmed.Contains('\0'))
                return true;
        }

        if (!hasNonEmpty)
            return true;

        if (htmlBlobCount > 0 && htmlBlobCount == values.Count(kv => !string.IsNullOrWhiteSpace(kv.Value)))
            return true;

        return false;
    }

    public static (Dictionary<string, string?> Normalized, int MissingCells, int InvalidTypeCells) NormalizeAndAudit(
        IReadOnlyDictionary<string, string?> rawValues,
        IReadOnlyList<ColumnDefinition> columns)
    {
        if (columns.Count == 0)
        {
            var copy = new Dictionary<string, string?>(rawValues, StringComparer.Ordinal);
            return (copy, copy.Count(kv => string.IsNullOrWhiteSpace(kv.Value)), 0);
        }

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        var ciLookup = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in rawValues)
            ciLookup.TryAdd(kv.Key, kv.Value);

        var missing = 0;
        var invalidType = 0;

        foreach (var col in columns)
        {
            string? raw = null;
            if (rawValues.TryGetValue(col.Name, out var exact))
                raw = exact;
            else if (ciLookup.TryGetValue(col.Name, out var ci))
                raw = ci;

            // No-hallucination rule: never invent missing data — explicitly keep null!
            if (string.IsNullOrWhiteSpace(raw) || IsSentinelMissing(raw))
            {
                result[col.Name] = null;
                missing++;
                continue;
            }

            var (ok, coerced) = ValueCoercer.Coerce(raw, col.DataType);
            if (!ok)
                invalidType++;
            result[col.Name] = ok ? coerced : raw.Trim();
        }

        return (result, missing, invalidType);
    }

    private static bool IsSentinelMissing(string raw)
    {
        var t = raw.Trim();
        return t is "?" or "N/A" or "n/a" or "NA" or "NULL" or "null" or "None" or "NaN" or "nan" or "-";
    }
}
