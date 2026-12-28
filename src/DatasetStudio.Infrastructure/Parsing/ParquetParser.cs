using System.Globalization;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using Parquet;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class ParquetParser : IDocumentParser
{
    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Parquet;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Parquet };
        if (content.Length == 0)
            return doc;

        try
        {
            using var ms = new MemoryStream(content, writable: false);
            return ParseStreamAsync(ms, maxRows: null, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            return doc;
        }
    }

    public async Task<ParsedDocument> ParseStreamAsync(Stream stream, int? maxRows = null, CancellationToken ct = default)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Parquet };
        if (stream.CanSeek && stream.Length == 0)
            return doc;

        using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct);
        var dataFields = reader.Schema.GetDataFields();
        if (dataFields.Length == 0)
            return doc;

        var table = new ParsedTable
        {
            Headers = dataFields.Select(f => f.Name).ToList()
        };

        var limit = maxRows ?? int.MaxValue;
        var totalRowsRead = 0;
        for (var rg = 0; rg < reader.RowGroupCount && totalRowsRead < limit; rg++)
        {
            ct.ThrowIfCancellationRequested();
            using var groupReader = reader.OpenRowGroupReader(rg);
            var columns = new Array[dataFields.Length];
            var groupRowCount = 0;

            for (var c = 0; c < dataFields.Length; c++)
            {
                var col = await groupReader.ReadColumnAsync(dataFields[c], ct);
                columns[c] = col.Data;
                if (c == 0)
                    groupRowCount = col.Data.Length;
            }

            var toTake = Math.Min(groupRowCount, limit - totalRowsRead);
            for (var r = 0; r < toTake; r++)
            {
                var row = new List<string?>(dataFields.Length);
                var hasValue = false;
                for (var c = 0; c < dataFields.Length; c++)
                {
                    var val = r < columns[c].Length ? FormatValue(columns[c].GetValue(r)) : null;
                    if (!string.IsNullOrWhiteSpace(val))
                        hasValue = true;
                    row.Add(val);
                }

                if (hasValue)
                    table.Rows.Add(row);
            }

            totalRowsRead += toTake;
        }

        if (table.Rows.Count > 0)
            doc.Tables.Add(table);

        return doc;
    }

    public static async Task<long?> GetTotalRowCountAsync(Stream stream, CancellationToken ct = default)
    {
        try
        {
            if (stream.CanSeek)
                stream.Position = 0;
            using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct);
            long total = 0;
            for (var i = 0; i < reader.RowGroupCount; i++)
                total += reader.RowGroups[i].RowCount;
            return total;
        }
        catch
        {
            return null;
        }
    }

    private static string? FormatValue(object? value)
    {
        if (value is null)
            return null;

        return value switch
        {
            string s => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
            bool b => b ? "true" : "false",
            DateTime dt => dt.TimeOfDay == TimeSpan.Zero
                ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : dt.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.TimeOfDay == TimeSpan.Zero
                ? dto.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : dto.ToString("O", CultureInfo.InvariantCulture),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            float f => float.IsNaN(f) || float.IsInfinity(f) ? null : f.ToString("R", CultureInfo.InvariantCulture),
            double d => double.IsNaN(d) || double.IsInfinity(d) ? null : d.ToString("R", CultureInfo.InvariantCulture),
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToBase64String(bytes),
            _ => value.ToString()
        };
    }
}
