using System.Globalization;
using System.Text;

namespace DatasetStudio.Domain.Rules;

public static class ColumnNameSanitizer
{
    private const int MaxBaseLength = 56;

    public static string ToIdentifier(string? rawHeader, ISet<string> usedNames)
    {
        var baseName = NormalizeBase(rawHeader);
        var candidate = baseName;
        var suffix = 2;

        while (usedNames.Contains(candidate))
        {
            var suffixStr = $"_{suffix}";
            var trimmedBase = baseName.Length + suffixStr.Length > 64
                ? baseName[..(64 - suffixStr.Length)]
                : baseName;
            candidate = $"{trimmedBase}{suffixStr}";
            suffix++;
        }

        usedNames.Add(candidate);
        return candidate;
    }

    public static string ToDisplayName(string? rawHeader, string fallbackIdentifier)
    {
        if (!string.IsNullOrWhiteSpace(rawHeader))
        {
            var trimmed = CollapseSpaces(rawHeader.Trim());
            return trimmed.Length > 120 ? trimmed[..120] : trimmed;
        }

        var parts = fallbackIdentifier.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return fallbackIdentifier;

        return string.Join(' ', parts.Select(p =>
            p.Length == 1
                ? char.ToUpperInvariant(p[0]).ToString()
                : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static string NormalizeBase(string? rawHeader)
    {
        if (string.IsNullOrWhiteSpace(rawHeader))
            return "col";

        var folded = FoldTurkishAndDiacritics(rawHeader.Trim());
        var sb = new StringBuilder(folded.Length);
        var prevUnderscore = false;

        foreach (var ch in folded)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevUnderscore = false;
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }

        var result = sb.ToString().Trim('_');
        if (string.IsNullOrEmpty(result))
            return "col";

        if (char.IsDigit(result[0]))
            result = "col_" + result;

        if (result.Length > MaxBaseLength)
            result = result[..MaxBaseLength].TrimEnd('_');

        return string.IsNullOrEmpty(result) ? "col" : result;
    }

    private static string FoldTurkishAndDiacritics(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            sb.Append(ch switch
            {
                'ı' or 'İ' => 'i',
                'ş' or 'Ş' => 's',
                'ğ' or 'Ğ' => 'g',
                'ü' or 'Ü' => 'u',
                'ö' or 'Ö' => 'o',
                'ç' or 'Ç' => 'c',
                _ => ch
            });
        }

        var decomposed = sb.ToString().Normalize(NormalizationForm.FormD);
        var clean = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                clean.Append(ch);
        }

        return clean.ToString().Normalize(NormalizationForm.FormC);
    }

    private static string CollapseSpaces(string value)
    {
        var sb = new StringBuilder(value.Length);
        var prevSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }
}
