using System.Globalization;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using Parquet;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class ParquetParser : IDocumentParser
{
    private const int MaxRows = 25_000;

    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Parquet;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Parquet };
        if (content.Length == 0)
            return doc;

        try
        {
            var table = ParseAsync(content).GetAwaiter().GetResult();
            if (table is not null)
                doc.Tables.Add(table);
        }
        catch
        {
            // Leave doc without tables if Parquet payload is corrupt.
        }

        return doc;
    }

    private static async Task<ParsedTable?> ParseAsync(byte[] content)
    {
        using var ms = new MemoryStream(content, writable: false);
        using var reader = await ParquetReader.CreateAsync(ms);
        var dataFields = reader.Schema.GetDataFields();
        if (dataFields.Length == 0)
            return null;

        var table = new ParsedTable
        {
            Headers = dataFields.Select(f => f.Name).ToList()
        };

        var totalRowsRead = 0;
        for (var rg = 0; rg < reader.RowGroupCount && totalRowsRead < MaxRows; rg++)
        {
            using var groupReader = reader.OpenRowGroupReader(rg);
            var columns = new Array[dataFields.Length];
            var groupRowCount = 0;

            for (var c = 0; c < dataFields.Length; c++)
            {
                var col = await groupReader.ReadColumnAsync(dataFields[c]);
                columns[c] = col.Data;
                if (c == 0)
                    groupRowCount = col.Data.Length;
            }

            var toTake = Math.Min(groupRowCount, MaxRows - totalRowsRead);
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

        return table.Rows.Count > 0 ? table : null;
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
