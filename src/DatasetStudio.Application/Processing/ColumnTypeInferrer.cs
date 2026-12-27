using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Processing;

public static class ColumnTypeInferrer
{
    private const int MaxSamples = 50;
    private const double Threshold = 0.90;

    private static readonly HashSet<string> StrictBoolTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "yes", "no", "evet", "hayir", "hayır", "var", "yok", "t", "f", "y", "n"
    };

    private static readonly HashSet<string> BinaryDigitTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "0", "1"
    };

    public static ColumnDataType InferType(IEnumerable<string?> sampleValues)
    {
        var samples = new List<string>(MaxSamples);
        foreach (var raw in sampleValues)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                samples.Add(raw.Trim());
                if (samples.Count >= MaxSamples)
                    break;
            }
        }

        if (samples.Count == 0)
            return ColumnDataType.Text;

        // 1. Boolean: only when distinct values are strict bool words, or strictly {0,1} (with >= 2 samples and both or explicit words)
        if (LooksBoolean(samples))
            return ColumnDataType.Boolean;

        // 2. Integer
        if (MatchesRate(samples, ColumnDataType.Integer) >= Threshold)
            return ColumnDataType.Integer;

        // 3. Decimal
        if (MatchesRate(samples, ColumnDataType.Decimal) >= Threshold)
            return ColumnDataType.Decimal;

        // 4. Date
        if (MatchesRate(samples, ColumnDataType.Date) >= Threshold)
            return ColumnDataType.Date;

        // 5. Email
        if (MatchesRate(samples, ColumnDataType.Email) >= Threshold)
            return ColumnDataType.Email;

        // 6. Url
        if (MatchesRate(samples, ColumnDataType.Url) >= Threshold)
            return ColumnDataType.Url;

        return ColumnDataType.Text;
    }

    private static bool LooksBoolean(List<string> samples)
    {
        var allStrictBool = true;
        var allBinaryDigits = true;
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in samples)
        {
            distinct.Add(s);
            if (!StrictBoolTokens.Contains(s))
                allStrictBool = false;
            if (!BinaryDigitTokens.Contains(s))
                allBinaryDigits = false;
        }

        if (allStrictBool)
            return true;

        // Only treat 0/1 columns as Boolean when we see BOTH 0 and 1 across multiple rows
        // (avoids turning single-value count columns like "0" into Boolean).
        return allBinaryDigits && samples.Count >= 4 && distinct.Count == 2;
    }

    private static double MatchesRate(List<string> samples, ColumnDataType type)
    {
        var okCount = 0;
        foreach (var s in samples)
        {
            var (ok, _) = ValueCoercer.Coerce(s, type);
            if (ok)
                okCount++;
        }
        return (double)okCount / samples.Count;
    }
}
