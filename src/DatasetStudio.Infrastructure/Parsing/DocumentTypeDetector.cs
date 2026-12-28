using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class DocumentTypeDetector : IDocumentTypeDetector
{
    public DocumentKind Detect(string? urlOrFileName, string? contentType, ReadOnlySpan<byte> headerBytes)
    {
        // 1. Magic bytes
        if (headerBytes.Length >= 4)
        {
            if (headerBytes[0] == 0x25 && headerBytes[1] == 0x50 && headerBytes[2] == 0x44 && headerBytes[3] == 0x46)
                return DocumentKind.Pdf;

            if (headerBytes[0] == 0x50 && headerBytes[1] == 0x4B && headerBytes[2] == 0x03 && headerBytes[3] == 0x04)
            {
                var pkExt = ExtractExtension(urlOrFileName);
                var pkMime = NormalizeMime(contentType);
                if (pkExt == ".zip" || pkMime is "application/zip" or "application/x-zip-compressed")
                    return DocumentKind.Zip;
                return DocumentKind.Xlsx;
            }

            if (headerBytes[0] == 0x50 && headerBytes[1] == 0x41 && headerBytes[2] == 0x52 && headerBytes[3] == 0x31)
                return DocumentKind.Parquet;
        }

        var ext = ExtractExtension(urlOrFileName);
        var mime = NormalizeMime(contentType);

        // 2. Content-Type (preferring explicit binary/structured MIME types)
        if (!string.IsNullOrEmpty(mime))
        {
            switch (mime)
            {
                case "application/pdf":
                    return DocumentKind.Pdf;
                case "application/zip":
                case "application/x-zip-compressed":
                    return DocumentKind.Zip;
                case "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet":
                    return DocumentKind.Xlsx;
                case "application/vnd.apache.parquet":
                case "application/x-parquet":
                    return DocumentKind.Parquet;
                case "text/html":
                case "application/xhtml+xml":
                    return DocumentKind.Html;
                case "text/csv":
                case "application/csv":
                case "text/tab-separated-values":
                    return DocumentKind.Csv;
                case "application/x-ndjson":
                case "application/jsonl":
                case "application/jsonlines":
                case "text/x-ndjson":
                    return DocumentKind.Jsonl;
                case "application/json":
                case "text/json":
                    return ext is ".jsonl" or ".ndjson" ? DocumentKind.Jsonl : DocumentKind.Json;
                default:
                    if (mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
                        return ext is ".jsonl" or ".ndjson" ? DocumentKind.Jsonl : DocumentKind.Json;
                    break;
            }
        }

        // 3. URL / filename extension
        if (!string.IsNullOrEmpty(ext))
        {
            switch (ext)
            {
                case ".html":
                case ".htm":
                case ".xhtml":
                    return DocumentKind.Html;
                case ".csv":
                case ".tsv":
                    return DocumentKind.Csv;
                case ".jsonl":
                case ".ndjson":
                    return DocumentKind.Jsonl;
                case ".json":
                    return DocumentKind.Json;
                case ".xlsx":
                    return DocumentKind.Xlsx;
                case ".zip":
                    return DocumentKind.Zip;
                case ".parquet":
                    return DocumentKind.Parquet;
                case ".pdf":
                    return DocumentKind.Pdf;
                case ".txt":
                case ".md":
                case ".log":
                    return DocumentKind.Text;
            }
        }

        // 4. Lightweight header content sniffing
        if (!headerBytes.IsEmpty)
        {
            var span = headerBytes;
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                span = span[3..];

            var sampleLen = Math.Min(span.Length, 2048);
            var sample = Encoding.UTF8.GetString(span[..sampleLen]).TrimStart();
            if (sample.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
                sample.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                return DocumentKind.Html;
            }

            if (sample.StartsWith('{') || sample.StartsWith('['))
                return DocumentKind.Json;

            if (LooksLikeDelimitedText(sample))
                return DocumentKind.Csv;
        }

        if (mime is "text/plain")
            return DocumentKind.Text;

        return DocumentKind.Unknown;
    }

    private static bool LooksLikeDelimitedText(string sample)
    {
        if (string.IsNullOrWhiteSpace(sample) || sample.StartsWith('<'))
            return false;

        var lines = sample.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Take(3)
            .ToList();

        if (lines.Count < 2)
            return false;

        foreach (var delim in new[] { ',', ';', '\t' })
        {
            var c1 = CountDelimiterOutsideQuotes(lines[0], delim);
            var c2 = CountDelimiterOutsideQuotes(lines[1], delim);
            if (c1 >= 1 && c1 == c2)
                return true;
        }

        return false;
    }

    private static int CountDelimiterOutsideQuotes(string line, char delim)
    {
        var inQuotes = false;
        var count = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    i++;
                else
                    inQuotes = !inQuotes;
            }
            else if (ch == delim && !inQuotes)
            {
                count++;
            }
        }
        return count;
    }

    private static string NormalizeMime(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return string.Empty;

        var semi = contentType.IndexOf(';');
        var mime = semi >= 0 ? contentType[..semi] : contentType;
        return mime.Trim().ToLowerInvariant();
    }

    private static string ExtractExtension(string? urlOrFileName)
    {
        if (string.IsNullOrWhiteSpace(urlOrFileName))
            return string.Empty;

        var cleaned = urlOrFileName.Trim();
        var hashIdx = cleaned.IndexOf('#');
        if (hashIdx >= 0) cleaned = cleaned[..hashIdx];
        var queryIdx = cleaned.IndexOf('?');
        if (queryIdx >= 0) cleaned = cleaned[..queryIdx];

        try
        {
            return Path.GetExtension(cleaned).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }
}
