using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DatasetStudio.Domain.ValueObjects;

/// <summary>
/// Canonical flat JSON object representation for dataset record values (keyed by column Name, string? values).
/// </summary>
public static class RecordData
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static Dictionary<string, string?> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, string?>(StringComparer.Ordinal);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var result = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                result[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    _ => prop.Value.GetRawText()
                };
            }
            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, string?>(StringComparer.Ordinal);
        }
    }

    public static string Serialize(IDictionary<string, string?> values)
    {
        var sorted = new SortedDictionary<string, string?>(values, StringComparer.Ordinal);
        return JsonSerializer.Serialize(sorted, SerializerOptions);
    }

    public static string ComputeContentHash(IDictionary<string, string?> values, IEnumerable<string>? keyColumns = null)
    {
        var sb = new StringBuilder();
        var keys = keyColumns is not null
            ? keyColumns.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Distinct(StringComparer.OrdinalIgnoreCase)
            : values.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase);

        foreach (var key in keys)
        {
            var raw = values.TryGetValue(key, out var v) ? v : null;
            if (raw is null)
            {
                foreach (var kv in values)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        raw = kv.Value;
                        break;
                    }
                }
            }

            var norm = NormalizeForHash(raw);
            sb.Append(key.Trim().ToLowerInvariant());
            sb.Append('=');
            sb.Append(norm.Length);
            sb.Append(':');
            sb.Append(norm);
            sb.Append('|');
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(bytes);
    }

    public static string ComputeContentHash(string? dataJson, IEnumerable<string>? keyColumns = null)
        => ComputeContentHash(Deserialize(dataJson), keyColumns);

    public static string NormalizeForHash(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        var sb = new StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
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
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    public static bool IsEmptyRecord(IDictionary<string, string?> values)
        => values.Values.All(string.IsNullOrWhiteSpace);
}
