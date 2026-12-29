using System.Text;
using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class JsonlParser : IDocumentParser
{
    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Jsonl;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        if (content.Length == 0)
            return new ParsedDocument { Kind = DocumentKind.Jsonl };

        using var ms = new MemoryStream(content, writable: false);
        return ParseStream(ms, baseUrl);
    }

    public ParsedDocument ParseStream(Stream stream, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Jsonl };
        if (stream is null || (stream.CanSeek && stream.Length == 0))
            return doc;

        var rows = new List<Dictionary<string, string?>>();
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            try
            {
                using var json = JsonDocument.Parse(trimmed);
                if (json.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var flat = new Dictionary<string, string?>(StringComparer.Ordinal);
                    JsonParser.FlattenElement(json.RootElement, string.Empty, flat);
                    rows.Add(flat);
                }
            }
            catch (JsonException)
            {
                // Skip malformed JSONL lines gracefully
            }
        }

        var table = JsonParser.BuildTable(rows);
        if (table is not null)
            doc.Tables.Add(table);

        return doc;
    }
}
