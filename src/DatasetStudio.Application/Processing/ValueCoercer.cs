using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public static partial class ValueCoercer
{
    private static readonly CultureInfo TrCulture = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly HashSet<string> TrueValues = new(StringComparer.Ordinal)
    {
        "true", "1", "yes", "evet", "y", "t", "var"
    };

    private static readonly HashSet<string> FalseValues = new(StringComparer.Ordinal)
    {
        "false", "0", "no", "hayir", "n", "f", "yok"
    };

    private static readonly string[] TrDateFormats =
    [
        "dd.MM.yyyy",
        "d.M.yyyy",
        "dd.MM.yyyy HH:mm",
        "d.M.yyyy HH:mm",
        "dd.MM.yyyy HH:mm:ss",
        "d.M.yyyy HH:mm:ss"
    ];

    private static readonly string[] IsoDateOnlyFormats =
    [
        "yyyy-MM-dd"
    ];

    private static readonly string[] IsoDateTimeLocalFormats =
    [
        "yyyy-MM-ddTHH:mm",
        "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF"
    ];

    private static readonly string[] IsoDateTimeOffsetFormats =
    [
        "yyyy-MM-ddTHH:mm:ssZ",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFFZ",
        "yyyy-MM-ddTHH:mm:sszzz",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz",
        "yyyy-MM-ddTHH:mmZ",
        "yyyy-MM-ddTHH:mmzzz",
        "O"
    ];

    private static readonly string[] InvariantDateFormats =
    [
        "yyyy/MM/dd",
        "yyyy/M/d",
        "yyyy/MM/dd HH:mm",
        "yyyy/MM/dd HH:mm:ss",
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd/MM/yyyy HH:mm",
        "dd/MM/yyyy HH:mm:ss",
        "MM/dd/yyyy",
        "M/d/yyyy",
        "MM/dd/yyyy HH:mm",
        "MM/dd/yyyy HH:mm:ss",
        "dd-MM-yyyy",
        "d-M-yyyy",
        "dd-MM-yyyy HH:mm",
        "dd-MM-yyyy HH:mm:ss"
    ];

    [GeneratedRegex(@"^[+-]?\d{1,3}(\.\d{3})+$")]
    private static partial Regex DotThousandsIntRegex();

    [GeneratedRegex(@"^[+-]?\d{1,3}(,\d{3})+$")]
    private static partial Regex CommaThousandsIntRegex();

    [GeneratedRegex(@"^[+-]?\d{1,3}([\s\u00A0\u202F]\d{3})+$")]
    private static partial Regex SpaceThousandsIntRegex();

    [GeneratedRegex(@"^[+-]?[1-9]\d{0,2}\.\d{3}$")]
    private static partial Regex AmbiguousDotThousandsRegex();

    [GeneratedRegex(@"^[+-]?[1-9]\d{0,2},\d{3}$")]
    private static partial Regex AmbiguousCommaThousandsRegex();

    [GeneratedRegex(@"^(?:(₺|\$|€|£|TL|TRY|USD|EUR|GBP)\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingCurrencyRegex();

    [GeneratedRegex(@"(?:\s*(₺|\$|€|£|TL|TRY|USD|EUR|GBP))+$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingCurrencyRegex();

    [GeneratedRegex(@"(?:\s*(?:%|kg|mg|cm|mm|km|ml|yrs|years|year|yıl|yil|adet|g|m|l))$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingUnitRegex();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$")]
    private static partial Regex EmailRegex();

    public static (bool Ok, string? Value) Coerce(string? raw, ColumnDataType type)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (true, null);

        var trimmed = raw.Trim();

        return type switch
        {
            ColumnDataType.Text or ColumnDataType.Category => (true, trimmed),
            ColumnDataType.Integer => CoerceInteger(trimmed),
            ColumnDataType.Decimal => CoerceDecimal(trimmed),
            ColumnDataType.Boolean => CoerceBoolean(trimmed),
            ColumnDataType.Date => CoerceDate(trimmed),
            ColumnDataType.Url => CoerceUrl(trimmed),
            ColumnDataType.Email => CoerceEmail(trimmed),
            _ => (true, trimmed)
        };
    }

    public static bool IsValid(string? value, ColumnDataType type) => Coerce(value, type).Ok;

    public static Dictionary<string, string?> CoerceRecord(
        IReadOnlyDictionary<string, string?> values,
        IReadOnlyList<ColumnDefinition> columns)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (columns.Count == 0)
            return result;

        var ciLookup = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in values)
        {
            if (!ciLookup.ContainsKey(kv.Key))
                ciLookup[kv.Key] = kv.Value;
        }

        foreach (var col in columns)
        {
            string? raw = null;
            if (values.TryGetValue(col.Name, out var exact))
            {
                raw = exact;
            }
            else if (ciLookup.TryGetValue(col.Name, out var ci))
            {
                raw = ci;
            }

            var (_, coerced) = Coerce(raw, col.DataType);
            result[col.Name] = coerced;
        }

        return result;
    }

    private static (bool Ok, string? Value) CoerceInteger(string trimmed)
    {
        var cleaned = trimmed.Replace('\u2212', '-').Trim();

        if (long.TryParse(cleaned, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var direct))
            return (true, direct.ToString(CultureInfo.InvariantCulture));

        if (DotThousandsIntRegex().IsMatch(cleaned))
        {
            var digits = cleaned.Replace(".", string.Empty, StringComparison.Ordinal);
            if (long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val))
                return (true, val.ToString(CultureInfo.InvariantCulture));
        }

        if (CommaThousandsIntRegex().IsMatch(cleaned))
        {
            var digits = cleaned.Replace(",", string.Empty, StringComparison.Ordinal);
            if (long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val))
                return (true, val.ToString(CultureInfo.InvariantCulture));
        }

        if (SpaceThousandsIntRegex().IsMatch(cleaned))
        {
            var digits = StripSpaces(cleaned);
            if (long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val))
                return (true, val.ToString(CultureInfo.InvariantCulture));
        }

        // Reject values that aren't exact integers (e.g. "12.5")
        return (false, trimmed);
    }

    private static (bool Ok, string? Value) CoerceDecimal(string trimmed)
    {
        var cleaned = trimmed.Replace('\u2212', '-').Trim();

        // Preserve leading sign even when placed before a currency symbol (e.g. "-₺1.234,56")
        var sign = string.Empty;
        if (cleaned.Length > 0 && cleaned[0] is '-' or '+')
        {
            sign = cleaned[..1];
            cleaned = cleaned[1..].Trim();
        }

        var hasTrCurrency = false;
        var hasEnCurrency = false;

        var leadMatch = LeadingCurrencyRegex().Match(cleaned);
        if (leadMatch.Success)
        {
            DetectCurrencyHint(leadMatch.Value, ref hasTrCurrency, ref hasEnCurrency);
            cleaned = cleaned[leadMatch.Length..].Trim();
        }

        // Also allow sign immediately after a leading currency symbol (e.g. "₺ -100")
        if (sign.Length == 0 && cleaned.Length > 0 && cleaned[0] is '-' or '+')
        {
            sign = cleaned[..1];
            cleaned = cleaned[1..].Trim();
        }

        var trailMatch = TrailingCurrencyRegex().Match(cleaned);
        if (trailMatch.Success)
        {
            DetectCurrencyHint(trailMatch.Value, ref hasTrCurrency, ref hasEnCurrency);
            cleaned = cleaned[..trailMatch.Index].Trim();
        }

        var unitMatch = TrailingUnitRegex().Match(cleaned);
        if (unitMatch.Success)
        {
            cleaned = cleaned[..unitMatch.Index].Trim();
        }

        if (cleaned.Length == 0)
            return (false, trimmed);

        cleaned = StripSpaces(cleaned);
        if (cleaned.Length == 0)
            return (false, trimmed);

        var lastDot = cleaned.LastIndexOf('.');
        var lastComma = cleaned.LastIndexOf(',');

        string normalized;
        if (lastDot >= 0 && lastComma >= 0)
        {
            if (lastComma > lastDot)
            {
                // TR style: 1.234,56
                normalized = cleaned.Replace(".", string.Empty, StringComparison.Ordinal)
                                    .Replace(',', '.');
            }
            else
            {
                // EN style: 1,234.56
                normalized = cleaned.Replace(",", string.Empty, StringComparison.Ordinal);
            }
        }
        else if (lastComma >= 0)
        {
            var commaCount = cleaned.Count(c => c == ',');
            if (commaCount > 1)
            {
                normalized = cleaned.Replace(",", string.Empty, StringComparison.Ordinal);
            }
            else if (hasEnCurrency && AmbiguousCommaThousandsRegex().IsMatch(cleaned))
            {
                normalized = cleaned.Replace(",", string.Empty, StringComparison.Ordinal);
            }
            else
            {
                normalized = cleaned.Replace(',', '.');
            }
        }
        else if (lastDot >= 0)
        {
            var dotCount = cleaned.Count(c => c == '.');
            if (dotCount > 1)
            {
                normalized = cleaned.Replace(".", string.Empty, StringComparison.Ordinal);
            }
            else if (hasTrCurrency && AmbiguousDotThousandsRegex().IsMatch(cleaned))
            {
                normalized = cleaned.Replace(".", string.Empty, StringComparison.Ordinal);
            }
            else
            {
                normalized = cleaned;
            }
        }
        else
        {
            normalized = cleaned;
        }

        const NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (decimal.TryParse(sign + normalized, styles, CultureInfo.InvariantCulture, out var dec))
        {
            return (true, dec.ToString(CultureInfo.InvariantCulture));
        }

        return (false, trimmed);
    }

    private static void DetectCurrencyHint(string token, ref bool hasTrCurrency, ref bool hasEnCurrency)
    {
        if (token.Contains('₺') || token.Contains("TL", StringComparison.OrdinalIgnoreCase) || token.Contains("TRY", StringComparison.OrdinalIgnoreCase))
            hasTrCurrency = true;
        if (token.Contains('$') || token.Contains('£') || token.Contains("USD", StringComparison.OrdinalIgnoreCase) || token.Contains("GBP", StringComparison.OrdinalIgnoreCase))
            hasEnCurrency = true;
    }

    private static string StripSpaces(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is not (' ' or '\u00A0' or '\u202F' or '\t'))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static (bool Ok, string? Value) CoerceBoolean(string trimmed)
    {
        var folded = SchemaMapper.FoldTurkish(trimmed).ToLowerInvariant();
        if (TrueValues.Contains(folded))
            return (true, "true");
        if (FalseValues.Contains(folded))
            return (true, "false");
        return (false, trimmed);
    }

    private static (bool Ok, string? Value) CoerceDate(string trimmed)
    {
        if (DateTime.TryParseExact(trimmed, IsoDateOnlyFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var isoDate))
            return (true, isoDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        if (DateTimeOffset.TryParseExact(trimmed, IsoDateTimeOffsetFormats, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.TimeOfDay == TimeSpan.Zero
                ? (true, dto.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : (true, dto.ToString("O", CultureInfo.InvariantCulture));
        }

        if (DateTime.TryParseExact(trimmed, IsoDateTimeLocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var isoLocal))
        {
            return isoLocal.TimeOfDay == TimeSpan.Zero
                ? (true, isoLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : (true, isoLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }

        if (DateTime.TryParseExact(trimmed, TrDateFormats, TrCulture, DateTimeStyles.None, out var trDt))
        {
            return trDt.TimeOfDay == TimeSpan.Zero
                ? (true, trDt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : (true, trDt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }

        if (DateTime.TryParseExact(trimmed, InvariantDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var invDt))
        {
            return invDt.TimeOfDay == TimeSpan.Zero
                ? (true, invDt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : (true, invDt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }

        // Month-name formats (EN/TR, e.g. "Jan 15, 2025", "15 Ocak 2025", RFC1123)
        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var enParsed))
        {
            return enParsed.TimeOfDay == TimeSpan.Zero
                ? (true, enParsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : (true, enParsed.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }
        if (DateTime.TryParse(trimmed, TrCulture, DateTimeStyles.AllowWhiteSpaces, out var trParsed))
        {
            return trParsed.TimeOfDay == TimeSpan.Zero
                ? (true, trParsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : (true, trParsed.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }

        return (false, trimmed);
    }

    private static (bool Ok, string? Value) CoerceUrl(string trimmed)
    {
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            return (true, trimmed);
        }
        return (false, trimmed);
    }

    private static (bool Ok, string? Value) CoerceEmail(string trimmed)
    {
        if (!EmailRegex().IsMatch(trimmed))
            return (false, trimmed);

        if (MailAddress.TryCreate(trimmed, out var addr) &&
            string.Equals(addr.Address, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return (true, trimmed.ToLowerInvariant());
        }

        return (false, trimmed);
    }
}
