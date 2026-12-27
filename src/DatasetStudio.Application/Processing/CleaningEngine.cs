using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public static partial class CleaningEngine
{
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static CleaningOutcome Run(
        IReadOnlyList<ProcessingRecord> records,
        IReadOnlyList<CleaningStep> steps,
        IReadOnlyList<ColumnDefinition> columns)
    {
        var outcome = new CleaningOutcome();
        if (records.Count == 0)
            return outcome;

        var colTypes = new Dictionary<string, ColumnDataType>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
            colTypes[col.Name] = col.DataType;

        var orderedIds = new List<Guid>(records.Count);
        var originals = new Dictionary<Guid, Dictionary<string, string?>>(records.Count);
        var working = new List<ProcessingRecord>(records.Count);
        var state = new Dictionary<Guid, string>(records.Count);

        foreach (var rec in records)
        {
            orderedIds.Add(rec.Id);
            originals[rec.Id] = new Dictionary<string, string?>(rec.Values, StringComparer.Ordinal);
            working.Add(new ProcessingRecord
            {
                Id = rec.Id,
                Values = new Dictionary<string, string?>(rec.Values, StringComparer.Ordinal),
                ContentHash = rec.ContentHash
            });
            state[rec.Id] = "keep";
        }

        var workingById = working.ToDictionary(r => r.Id);

        foreach (var step in steps)
        {
            var kind = (step.Kind ?? string.Empty).Trim().ToLowerInvariant();
            switch (kind)
            {
                case "filter":
                    ApplyFilter(working, step, colTypes, outcome, state);
                    break;
                case "transform":
                    ApplyTransform(working, step, columns, colTypes);
                    break;
                case "dedupe":
                    ApplyDedupe(working, step, outcome, state);
                    break;
            }
        }

        var survivingIds = new HashSet<Guid>(working.Select(r => r.Id));
        foreach (var rec in working)
        {
            var before = originals[rec.Id];
            var changed = DiffColumns(before, rec.Values);
            if (changed.Count > 0)
            {
                outcome.ModifiedIds.Add(rec.Id);
                rec.ContentHash = RecordData.ComputeContentHash(rec.Values);
                state[rec.Id] = "modify";
            }
            else if (string.IsNullOrEmpty(rec.ContentHash))
            {
                rec.ContentHash = RecordData.ComputeContentHash(rec.Values);
            }
            outcome.Kept.Add(rec);
        }

        foreach (var id in orderedIds)
        {
            var before = originals[id];
            var rec = workingById[id];
            var after = new Dictionary<string, string?>(rec.Values, StringComparer.Ordinal);
            var changed = DiffColumns(before, after);
            var action = survivingIds.Contains(id) ? (changed.Count > 0 ? "modify" : "keep") : state[id];
            outcome.Rows.Add(new CleaningPreviewRowDto(id, action, before, after, changed));
        }

        return outcome;
    }

    private static void ApplyFilter(
        List<ProcessingRecord> working,
        CleaningStep step,
        Dictionary<string, ColumnDataType> colTypes,
        CleaningOutcome outcome,
        Dictionary<Guid, string> state)
    {
        var isRemoveMode = string.Equals(step.Mode, "remove", StringComparison.OrdinalIgnoreCase);
        var colType = step.Column is not null && colTypes.TryGetValue(step.Column, out var dt)
            ? dt
            : ColumnDataType.Text;

        var surviving = new List<ProcessingRecord>(working.Count);
        foreach (var rec in working)
        {
            var matches = MatchesFilter(rec, step, colType);
            var keep = isRemoveMode ? !matches : matches;
            if (keep)
            {
                surviving.Add(rec);
            }
            else
            {
                outcome.RemovedIds.Add(rec.Id);
                state[rec.Id] = "remove";
            }
        }

        working.Clear();
        working.AddRange(surviving);
    }

    private static bool MatchesFilter(ProcessingRecord rec, CleaningStep step, ColumnDataType colType)
    {
        if (string.IsNullOrWhiteSpace(step.Column))
            return true;

        var val = GetValueCaseInsensitive(rec.Values, step.Column);
        var op = (step.Operation ?? string.Empty).Trim().ToLowerInvariant();
        var target = step.Value;

        return op switch
        {
            "equals" => ValuesEqual(val, target, colType),
            "notequals" => !ValuesEqual(val, target, colType),
            "contains" => val is not null && target is not null &&
                          val.Contains(target, StringComparison.OrdinalIgnoreCase),
            "notcontains" => val is null || target is null ||
                             !val.Contains(target, StringComparison.OrdinalIgnoreCase),
            "startswith" => val is not null && target is not null &&
                            val.StartsWith(target, StringComparison.OrdinalIgnoreCase),
            "endswith" => val is not null && target is not null &&
                          val.EndsWith(target, StringComparison.OrdinalIgnoreCase),
            "regex" => MatchesRegex(val, target),
            "isempty" => string.IsNullOrWhiteSpace(val),
            "isnotempty" => !string.IsNullOrWhiteSpace(val),
            "gt" => CompareValues(val, target, colType, out var c1) && c1 > 0,
            "gte" => CompareValues(val, target, colType, out var c2) && c2 >= 0,
            "lt" => CompareValues(val, target, colType, out var c3) && c3 < 0,
            "lte" => CompareValues(val, target, colType, out var c4) && c4 <= 0,
            "between" => CompareValues(val, target, colType, out var lo) && lo >= 0 &&
                         CompareValues(val, step.Value2, colType, out var hi) && hi <= 0,
            "inlist" => MatchesInList(val, target),
            _ => true
        };
    }

    private static bool ValuesEqual(string? val, string? target, ColumnDataType colType)
    {
        if (string.IsNullOrWhiteSpace(val) && string.IsNullOrWhiteSpace(target))
            return true;
        if (val is null || target is null)
            return false;

        if (string.Equals(val.Trim(), target.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        if (colType is ColumnDataType.Integer or ColumnDataType.Decimal)
        {
            if (TryParseDecimalValue(val, out var d1) && TryParseDecimalValue(target, out var d2))
                return d1 == d2;
        }

        return false;
    }

    private static bool MatchesRegex(string? val, string? pattern)
    {
        if (val is null || string.IsNullOrEmpty(pattern))
            return false;
        try
        {
            return Regex.IsMatch(val, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool CompareValues(string? val, string? target, ColumnDataType colType, out int comparison)
    {
        comparison = 0;
        if (string.IsNullOrWhiteSpace(val) || string.IsNullOrWhiteSpace(target))
            return false;

        if (colType == ColumnDataType.Date)
        {
            if (TryParseDateValue(val, out var d1) && TryParseDateValue(target, out var d2))
            {
                comparison = d1.CompareTo(d2);
                return true;
            }
            return false;
        }

        if (TryParseDecimalValue(val, out var n1) && TryParseDecimalValue(target, out var n2))
        {
            comparison = n1.CompareTo(n2);
            return true;
        }

        if (TryParseDateValue(val, out var dt1) && TryParseDateValue(target, out var dt2))
        {
            comparison = dt1.CompareTo(dt2);
            return true;
        }

        return false;
    }

    private static bool MatchesInList(string? val, string? listRaw)
    {
        if (string.IsNullOrWhiteSpace(listRaw))
            return false;
        var trimmed = val?.Trim();
        var items = listRaw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return items.Any(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static void ApplyTransform(
        List<ProcessingRecord> working,
        CleaningStep step,
        IReadOnlyList<ColumnDefinition> columns,
        Dictionary<string, ColumnDataType> colTypes)
    {
        var op = (step.Operation ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(op))
            return;

        var targetCols = ResolveTargetColumns(step.Column, columns, working);
        foreach (var colName in targetCols)
        {
            var colType = colTypes.TryGetValue(colName, out var dt) ? dt : ColumnDataType.Text;
            string? fillValue = null;
            if (op == "fillmissing")
            {
                fillValue = ComputeFillValue(working, colName, step);
            }

            foreach (var rec in working)
            {
                var actualKey = FindActualKey(rec.Values, colName) ?? colName;
                rec.Values.TryGetValue(actualKey, out var current);
                var updated = TransformValue(current, op, step, colType, fillValue);
                if (!string.Equals(current, updated, StringComparison.Ordinal))
                {
                    rec.Values[actualKey] = updated;
                }
            }
        }
    }

    private static List<string> ResolveTargetColumns(
        string? column,
        IReadOnlyList<ColumnDefinition> columns,
        List<ProcessingRecord> working)
    {
        if (!string.IsNullOrWhiteSpace(column) && column != "*")
            return [column];

        if (columns.Count > 0)
            return columns.Select(c => c.Name).ToList();

        return working
            .SelectMany(r => r.Values.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ComputeFillValue(List<ProcessingRecord> working, string colName, CleaningStep step)
    {
        var mode = (step.Mode ?? "constant").Trim().ToLowerInvariant();
        switch (mode)
        {
            case "constant":
                return step.Value;

            case "mean":
            {
                var nums = CollectDecimals(working, colName);
                if (nums.Count == 0) return step.Value;
                var avg = nums.Average();
                return avg.ToString(CultureInfo.InvariantCulture);
            }

            case "median":
            {
                var nums = CollectDecimals(working, colName);
                if (nums.Count == 0) return step.Value;
                nums.Sort();
                var mid = nums.Count / 2;
                var median = nums.Count % 2 == 1
                    ? nums[mid]
                    : (nums[mid - 1] + nums[mid]) / 2m;
                return median.ToString(CultureInfo.InvariantCulture);
            }

            case "mode":
            {
                var counts = new Dictionary<string, (string Original, int Count)>(StringComparer.OrdinalIgnoreCase);
                string? bestVal = null;
                var bestCount = 0;
                foreach (var rec in working)
                {
                    var v = GetValueCaseInsensitive(rec.Values, colName);
                    if (string.IsNullOrWhiteSpace(v))
                        continue;
                    var trimmed = v.Trim();
                    if (counts.TryGetValue(trimmed, out var entry))
                    {
                        var newCount = entry.Count + 1;
                        counts[trimmed] = (entry.Original, newCount);
                        if (newCount > bestCount)
                        {
                            bestCount = newCount;
                            bestVal = entry.Original;
                        }
                    }
                    else
                    {
                        counts[trimmed] = (trimmed, 1);
                        if (1 > bestCount)
                        {
                            bestCount = 1;
                            bestVal = trimmed;
                        }
                    }
                }
                return bestVal ?? step.Value;
            }

            default:
                return step.Value;
        }
    }

    private static List<decimal> CollectDecimals(List<ProcessingRecord> working, string colName)
    {
        var nums = new List<decimal>();
        foreach (var rec in working)
        {
            var v = GetValueCaseInsensitive(rec.Values, colName);
            if (TryParseDecimalValue(v, out var d))
                nums.Add(d);
        }
        return nums;
    }

    private static string? TransformValue(
        string? value,
        string op,
        CleaningStep step,
        ColumnDataType colType,
        string? fillValue)
    {
        return op switch
        {
            "trim" => value?.Trim(),
            "lower" => value?.ToLowerInvariant(),
            "upper" => value?.ToUpperInvariant(),
            "titlecase" => value is null
                ? null
                : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value.ToLowerInvariant()),
            "replace" => value is null || string.IsNullOrEmpty(step.Value)
                ? value
                : value.Replace(step.Value, step.Value2 ?? string.Empty, StringComparison.Ordinal),
            "regexreplace" => ApplyRegexReplace(value, step.Value, step.Value2 ?? string.Empty),
            "striphtml" => value is null ? null : StripHtml(value),
            "normalizewhitespace" => value is null ? null : WhitespaceRegex().Replace(value, " ").Trim(),
            "casttype" => ApplyCastType(value, step.Value, colType),
            "fillmissing" => string.IsNullOrWhiteSpace(value) ? fillValue : value,
            "setnull" => ShouldSetNull(value, step.Value) ? null : value,
            "normalizedate" => value is null ? null : (ValueCoercer.Coerce(value, ColumnDataType.Date) is { Ok: true, Value: var d } ? d : value),
            _ => value
        };
    }

    private static string? ApplyRegexReplace(string? value, string? pattern, string replacement)
    {
        if (value is null || string.IsNullOrEmpty(pattern))
            return value;
        try
        {
            return Regex.Replace(value, pattern, replacement, RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return value;
        }
        catch (RegexMatchTimeoutException)
        {
            return value;
        }
    }

    private static string StripHtml(string value)
    {
        var withoutTags = HtmlTagRegex().Replace(value, " ");
        var decoded = WebUtility.HtmlDecode(withoutTags);
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }

    private static string? ApplyCastType(string? value, string? targetTypeName, ColumnDataType fallback)
    {
        var targetType = fallback;
        if (!string.IsNullOrWhiteSpace(targetTypeName) &&
            Enum.TryParse<ColumnDataType>(targetTypeName.Trim(), ignoreCase: true, out var parsed))
        {
            targetType = parsed;
        }

        var (ok, coerced) = ValueCoercer.Coerce(value, targetType);
        return ok ? coerced : value;
    }

    private static bool ShouldSetNull(string? value, string? match)
    {
        if (string.IsNullOrWhiteSpace(match))
            return string.IsNullOrWhiteSpace(value);
        return value is not null && string.Equals(value.Trim(), match.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyDedupe(
        List<ProcessingRecord> working,
        CleaningStep step,
        CleaningOutcome outcome,
        Dictionary<Guid, string> state)
    {
        var duplicates = DuplicateDetector.Find(working, step.KeyColumns, step.Fuzzy);
        if (duplicates.Count == 0)
            return;

        var surviving = new List<ProcessingRecord>(working.Count - duplicates.Count);
        foreach (var rec in working)
        {
            if (duplicates.TryGetValue(rec.Id, out var firstId))
            {
                outcome.DuplicateOf[rec.Id] = firstId;
                state[rec.Id] = "duplicate";
            }
            else
            {
                surviving.Add(rec);
            }
        }

        working.Clear();
        working.AddRange(surviving);
    }

    private static bool TryParseDecimalValue(string? raw, out decimal result)
    {
        result = 0;
        var (ok, coerced) = ValueCoercer.Coerce(raw, ColumnDataType.Decimal);
        if (!ok || coerced is null)
            return false;
        return decimal.TryParse(coerced, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static bool TryParseDateValue(string? raw, out DateTimeOffset result)
    {
        result = default;
        var (ok, coerced) = ValueCoercer.Coerce(raw, ColumnDataType.Date);
        if (!ok || coerced is null)
            return false;
        return DateTimeOffset.TryParse(coerced, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out result);
    }

    private static string? GetValueCaseInsensitive(IDictionary<string, string?> values, string key)
    {
        if (values.TryGetValue(key, out var exact))
            return exact;
        foreach (var kv in values)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    private static string? FindActualKey(IDictionary<string, string?> values, string key)
    {
        if (values.ContainsKey(key))
            return key;
        foreach (var k in values.Keys)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                return k;
        }
        return null;
    }

    private static List<string> DiffColumns(
        Dictionary<string, string?> before,
        Dictionary<string, string?> after)
    {
        var changed = new List<string>();
        var keys = new HashSet<string>(before.Keys, StringComparer.Ordinal);
        keys.UnionWith(after.Keys);

        foreach (var k in keys)
        {
            before.TryGetValue(k, out var bv);
            after.TryGetValue(k, out var av);
            if (!string.Equals(bv, av, StringComparison.Ordinal))
                changed.Add(k);
        }
        return changed;
    }
}
