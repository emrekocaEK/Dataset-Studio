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
        if (content.Length == 0)
            return new ParsedDocument { Kind = DocumentKind.Csv };

        using var ms = new MemoryStream(content, writable: false);
        return ParseStream(ms, baseUrl);
    }

    public ParsedDocument ParseStream(Stream stream, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Csv };
        if (stream is null || (stream.CanSeek && stream.Length == 0))
            return doc;

        // Peek header slice to auto-detect delimiter without loading huge CSV files into a single string
        var firstSample = string.Empty;
        if (stream.CanSeek)
        {
            var startPos = stream.Position;
            var peekBuf = new byte[Math.Min(16384, (int)Math.Max(0, stream.Length - startPos))];
            var peekRead = stream.Read(peekBuf, 0, peekBuf.Length);
            stream.Position = startPos;
            firstSample = Encoding.UTF8.GetString(peekBuf, 0, peekRead);
        }

        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        if (string.IsNullOrWhiteSpace(firstSample))
        {
            firstSample = reader.ReadLine() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(firstSample))
                return doc;

            // Combine peeked first line with remaining stream
            using var prefixStream = new MemoryStream(Encoding.UTF8.GetBytes(firstSample + "\n"));
            var delimFallback = DetectDelimiter(firstSample);
            return ParseFromReader(new CompositeTextReader(new StringReader(firstSample + "\n"), reader), delimFallback, doc);
        }

        var delimiter = DetectDelimiter(firstSample);
        return ParseFromReader(reader, delimiter, doc);
    }

    private static ParsedDocument ParseFromReader(TextReader reader, char delimiter, ParsedDocument doc)
    {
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

        using var csv = new CsvReader(reader, config);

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

    private sealed class CompositeTextReader : TextReader
    {
        private readonly TextReader _first;
        private readonly TextReader _second;
        private bool _firstDone;

        public CompositeTextReader(TextReader first, TextReader second)
        {
            _first = first;
            _second = second;
        }

        public override int Read()
        {
            if (!_firstDone)
            {
                var c = _first.Read();
                if (c != -1) return c;
                _firstDone = true;
            }
            return _second.Read();
        }

        public override int Read(char[] buffer, int index, int count)
        {
            if (!_firstDone)
            {
                var read = _first.Read(buffer, index, count);
                if (read > 0) return read;
                _firstDone = true;
            }
            return _second.Read(buffer, index, count);
        }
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
