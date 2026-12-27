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
                return DocumentKind.Xlsx;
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
                case "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet":
                    return DocumentKind.Xlsx;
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
                case ".pdf":
                    return DocumentKind.Pdf;
                case ".txt":
                case ".md":
                case ".log":
                    return DocumentKind.Text;
            }
        }

        if (mime is "text/plain")
            return DocumentKind.Text;

        // 4. Lightweight header content sniffing
        if (!headerBytes.IsEmpty)
        {
            var span = headerBytes;
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                span = span[3..];

            var sampleLen = Math.Min(span.Length, 256);
            var sample = Encoding.UTF8.GetString(span[..sampleLen]).TrimStart();
            if (sample.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
                sample.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            {
                return DocumentKind.Html;
            }

            if (sample.StartsWith('{') || sample.StartsWith('['))
                return DocumentKind.Json;
        }

        return DocumentKind.Unknown;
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
