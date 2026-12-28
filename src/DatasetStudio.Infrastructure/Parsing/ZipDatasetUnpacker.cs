using System.IO.Compression;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Search;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed record ZipParsedEntry(
    string EntryPath,
    DocumentKind Kind,
    string? SplitHint,
    ParsedDocument Document);

public sealed class ZipDatasetUnpacker
{
    private readonly IEnumerable<IDocumentParser> _parsers;

    public ZipDatasetUnpacker(IEnumerable<IDocumentParser> parsers)
    {
        _parsers = parsers;
    }

    public async Task<IReadOnlyList<ZipParsedEntry>> UnpackAndParseAsync(
        Stream zipStream,
        long maxTotalUncompressedBytes = 1024L * 1024 * 1024,
        int? maxRowsPerEntry = null,
        CancellationToken ct = default)
    {
        var results = new List<ZipParsedEntry>();
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

        long totalUncompressed = 0;
        var parserList = _parsers.ToList();

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            // Skip directories, macOS junk, hidden files, and zip-slip attempts
            var fullName = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(entry.Name) ||
                fullName.Contains("__MACOSX/", StringComparison.OrdinalIgnoreCase) ||
                fullName.Contains("../", StringComparison.Ordinal) ||
                Path.GetFileName(fullName).StartsWith('.'))
            {
                continue;
            }

            var kind = CatalogHeaderProbe.InferFormatFromPath(fullName);
            if (kind is not (DocumentKind.Parquet or DocumentKind.Csv or DocumentKind.Jsonl or DocumentKind.Json or DocumentKind.Xlsx))
                continue;

            totalUncompressed += entry.Length;
            if (totalUncompressed > maxTotalUncompressedBytes)
                throw new InvalidOperationException($"ZIP archive uncompressed size exceeds limit ({maxTotalUncompressedBytes:N0} bytes).");

            var parser = parserList.FirstOrDefault(p => p.CanParse(kind));
            if (parser is null)
                continue;

            await using var entryStream = entry.Open();
            ParsedDocument parsed;
            if (kind == DocumentKind.Parquet && parser is ParquetParser pq)
            {
                using var ms = new MemoryStream();
                await entryStream.CopyToAsync(ms, ct);
                ms.Position = 0;
                parsed = await pq.ParseStreamAsync(ms, maxRowsPerEntry, ct);
            }
            else
            {
                using var ms = new MemoryStream();
                await entryStream.CopyToAsync(ms, ct);
                parsed = parser.Parse(ms.ToArray());

                if (maxRowsPerEntry.HasValue)
                {
                    foreach (var tbl in parsed.Tables)
                    {
                        if (tbl.Rows.Count > maxRowsPerEntry.Value)
                            tbl.Rows = tbl.Rows.Take(maxRowsPerEntry.Value).ToList();
                    }
                }
            }

            if (parsed.Tables.Count > 0)
            {
                results.Add(new ZipParsedEntry(
                    fullName,
                    kind,
                    CatalogHeaderProbe.InferSplitFromPath(fullName),
                    parsed));
            }
        }

        return results;
    }
}
