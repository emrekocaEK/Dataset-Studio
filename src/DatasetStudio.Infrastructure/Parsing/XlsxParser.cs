using System.Globalization;
using ClosedXML.Excel;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class XlsxParser : IDocumentParser
{
    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Xlsx;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Xlsx };
        if (content.Length == 0)
            return doc;

        using var ms = new MemoryStream(content, writable: false);
        using var workbook = new XLWorkbook(ms);

        foreach (var worksheet in workbook.Worksheets)
        {
            var range = worksheet.RangeUsed();
            if (range is null)
                continue;

            var rowCount = range.RowCount();
            var colCount = range.ColumnCount();
            if (rowCount == 0 || colCount == 0)
                continue;

            var table = new ParsedTable();
            var headerRow = range.FirstRow();
            for (var c = 1; c <= colCount; c++)
            {
                var val = FormatCell(headerRow.Cell(c));
                table.Headers.Add(string.IsNullOrWhiteSpace(val) ? $"Column{c}" : val);
            }

            for (var r = 2; r <= rowCount; r++)
            {
                var xlRow = range.Row(r);
                var rowValues = new List<string?>(colCount);
                var hasValue = false;

                for (var c = 1; c <= colCount; c++)
                {
                    var val = FormatCell(xlRow.Cell(c));
                    if (!string.IsNullOrWhiteSpace(val))
                        hasValue = true;
                    rowValues.Add(string.IsNullOrWhiteSpace(val) ? null : val);
                }

                if (hasValue)
                    table.Rows.Add(rowValues);
            }

            doc.Tables.Add(table);
        }

        return doc;
    }

    private static string? FormatCell(IXLCell cell)
    {
        if (cell.IsEmpty())
            return null;

        return cell.DataType switch
        {
            XLDataType.Boolean => cell.GetBoolean() ? "true" : "false",
            XLDataType.Number => cell.GetDouble().ToString(CultureInfo.InvariantCulture),
            XLDataType.DateTime => FormatDateTime(cell.GetDateTime()),
            _ => cell.GetString().Trim()
        };
    }

    private static string FormatDateTime(DateTime dt)
    {
        return dt.TimeOfDay == TimeSpan.Zero
            ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : dt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    }
}
