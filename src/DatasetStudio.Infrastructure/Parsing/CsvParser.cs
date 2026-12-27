using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class CsvParser : IDocumentParser
{
    private static readonly char[] CandidateDelimiters = [',', ';', '\t', '|'];

    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Csv;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Csv };
        if (content.Length == 0)
            return doc;

        using var ms = new MemoryStream(content, writable: false);
        using var reader = new StreamReader(ms, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(text))
            return doc;

        var delimiter = DetectDelimiter(text);
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            Delimiter = delimiter.ToString(),
            HasHeaderRecord = true,
            TrimOptions = TrimOptions.Trim,
            BadDataFound = null,
            MissingFieldFound = null,
            HeaderValidated = null,
            IgnoreBlankLines = true
        };

        using var stringReader = new StringReader(text);
        using var csv = new CsvReader(stringReader, config);

        if (!csv.Read())
            return doc;

        csv.ReadHeader();
        var rawHeaders = csv.HeaderRecord;
        if (rawHeaders is null || rawHeaders.Length == 0)
            return doc;

        var table = new ParsedTable();
        for (var i = 0; i < rawHeaders.Length; i++)
        {
            var h = rawHeaders[i]?.Trim().TrimStart('\uFEFF');
            table.Headers.Add(string.IsNullOrWhiteSpace(h) ? $"Column{i + 1}" : h);
        }

        while (csv.Read())
        {
            var row = new List<string?>(table.Headers.Count);
            var hasValue = false;
            for (var i = 0; i < table.Headers.Count; i++)
            {
                var field = csv.GetField(i);
                var val = string.IsNullOrWhiteSpace(field) ? null : field.Trim();
                if (val is not null)
                    hasValue = true;
                row.Add(val);
            }

            if (hasValue)
                table.Rows.Add(row);
        }

        doc.Tables.Add(table);
        return doc;
    }

    internal static char DetectDelimiter(string text)
    {
        var firstLine = string.Empty;
        using (var sr = new StringReader(text))
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    firstLine = line;
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(firstLine))
            return ',';

        var counts = new Dictionary<char, int>();
        foreach (var d in CandidateDelimiters)
            counts[d] = 0;

        var inQuotes = false;
        foreach (var ch in firstLine)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && counts.ContainsKey(ch))
            {
                counts[ch]++;
            }
        }

        var best = ',';
        var bestCount = 0;
        foreach (var d in CandidateDelimiters)
        {
            if (counts[d] > bestCount)
            {
                bestCount = counts[d];
                best = d;
            }
        }

        return best;
    }
}
