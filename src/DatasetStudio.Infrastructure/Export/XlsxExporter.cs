using System.Globalization;
using ClosedXML.Excel;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Export;

public sealed class XlsxExporter : IDatasetExporter
{
    private static readonly char[] InvalidSheetChars = ['\\', '/', '?', '*', '[', ']', ':'];

    public ExportFormat Format => ExportFormat.Xlsx;
    public string Extension => ".xlsx";
    public string ContentType => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public async Task WriteAsync(
        IAsyncEnumerable<ExportRow> rows,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        Stream output,
        CancellationToken ct = default)
    {
        var sheetName = SanitizeSheetName(options.SheetName);
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add(sheetName);

        var headers = new List<string>(columns.Count + (options.IncludeMetadataColumns ? 3 : 0));
        if (options.IncludeMetadataColumns)
        {
            headers.Add("_record_id");
            headers.Add("_source_url");
            headers.Add("_split");
        }
        foreach (var col in columns)
        {
            headers.Add(col.Name);
        }

        // Styled header row
        for (var c = 0; c < headers.Count; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = headers[c];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E293B");
            cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            cell.Style.Border.BottomBorderColor = XLColor.FromHtml("#0F172A");
        }

        var rowIdx = 2;
        await foreach (var row in rows.WithCancellation(ct))
        {
            var colIdx = 1;
            if (options.IncludeMetadataColumns)
            {
                ws.Cell(rowIdx, colIdx++).Value = row.RecordId.ToString();
                ws.Cell(rowIdx, colIdx++).Value = row.SourceUrl ?? string.Empty;
                ws.Cell(rowIdx, colIdx++).Value = row.Split.ToString();
            }

            foreach (var col in columns)
            {
                var cell = ws.Cell(rowIdx, colIdx++);
                var raw = CsvExporter.GetValue(row.Values, col.Name);
                SetTypedCellValue(cell, raw, col.DataType);
            }

            rowIdx++;
        }

        if (headers.Count > 0)
        {
            var lastRow = Math.Max(1, rowIdx - 1);
            var range = ws.Range(1, 1, lastRow, headers.Count);
            range.SetAutoFilter();
            ws.SheetView.FreezeRows(1);

            var adjustEndRow = Math.Min(lastRow, 200);
            ws.Columns(1, headers.Count).AdjustToContents(1, adjustEndRow, 8.0, 60.0);
        }

        if (output.CanSeek)
        {
            workbook.SaveAs(output);
            await output.FlushAsync(ct);
        }
        else
        {
            using var ms = new MemoryStream();
            workbook.SaveAs(ms);
            ms.Position = 0;
            await ms.CopyToAsync(output, ct);
            await output.FlushAsync(ct);
        }
    }

    private static void SetTypedCellValue(IXLCell cell, string? raw, ColumnDataType type)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            cell.Clear(XLClearOptions.Contents);
            return;
        }

        var (ok, coerced) = ValueCoercer.Coerce(raw, type);
        if (!ok || coerced is null)
        {
            cell.Value = raw;
            return;
        }

        switch (type)
        {
            case ColumnDataType.Integer:
                if (long.TryParse(coerced, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                {
                    cell.Value = intVal;
                    return;
                }
                break;

            case ColumnDataType.Decimal:
                if (double.TryParse(coerced, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal))
                {
                    cell.Value = dblVal;
                    return;
                }
                break;

            case ColumnDataType.Boolean:
                if (bool.TryParse(coerced, out var boolVal))
                {
                    cell.Value = boolVal;
                    return;
                }
                break;

            case ColumnDataType.Date:
                if (DateTime.TryParseExact(coerced, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
                {
                    cell.Value = dateOnly;
                    cell.Style.DateFormat.Format = "yyyy-mm-dd";
                    return;
                }
                if (DateTimeOffset.TryParse(coerced, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                {
                    cell.Value = dto.DateTime;
                    cell.Style.DateFormat.Format = dto.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm:ss";
                    return;
                }
                if (DateTime.TryParse(coerced, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                {
                    cell.Value = dt;
                    cell.Style.DateFormat.Format = dt.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm:ss";
                    return;
                }
                break;
        }

        cell.Value = coerced;
    }

    private static string SanitizeSheetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Dataset";

        var cleaned = new string(name.Trim().Where(ch => !InvalidSheetChars.Contains(ch)).ToArray()).Trim('\'', ' ');
        if (cleaned.Length == 0)
            return "Dataset";
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }
}
