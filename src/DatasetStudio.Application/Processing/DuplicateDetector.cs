using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public static partial class DuplicateDetector
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public static Dictionary<Guid, Guid> Find(
        IReadOnlyList<ProcessingRecord> records,
        IReadOnlyList<string>? keyColumns,
        bool fuzzy)
    {
        var duplicates = new Dictionary<Guid, Guid>();
        if (records.Count <= 1)
            return duplicates;

        IReadOnlyList<string>? effectiveKeys = null;
        if (keyColumns is not null)
        {
            var filtered = keyColumns.Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
            if (filtered.Count > 0)
                effectiveKeys = filtered;
        }

        var seen = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            string hash;
            if (!fuzzy)
            {
                hash = RecordData.ComputeContentHash(record.Values, effectiveKeys);
            }
            else
            {
                var normalizedValues = new Dictionary<string, string?>(record.Values.Count, StringComparer.Ordinal);
                foreach (var kv in record.Values)
                {
                    normalizedValues[kv.Key] = NormalizeFuzzy(kv.Value);
                }
                hash = RecordData.ComputeContentHash(normalizedValues, effectiveKeys);
            }

            if (seen.TryGetValue(hash, out var firstId))
            {
                if (firstId != record.Id)
                    duplicates[record.Id] = firstId;
            }
            else
            {
                seen[hash] = record.Id;
            }
        }

        return duplicates;
    }

    internal static string NormalizeFuzzy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var folded = SchemaMapper.FoldTurkish(value).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            var lower = char.ToLowerInvariant(ch);
            if (char.IsLetterOrDigit(lower))
                sb.Append(lower);
            else
                sb.Append(' ');
        }

        return MultiSpaceRegex().Replace(sb.ToString(), " ").Trim();
    }
}
