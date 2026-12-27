using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Export;

public sealed class CsvExporter : IDatasetExporter
{
    public ExportFormat Format => ExportFormat.Csv;
    public string Extension => ".csv";
    public string ContentType => "text/csv; charset=utf-8";

    public async Task WriteAsync(
        IAsyncEnumerable<ExportRow> rows,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        Stream output,
        CancellationToken ct = default)
    {
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            NewLine = "\n"
        };

        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), bufferSize: 16 * 1024, leaveOpen: true);
        await using var csv = new CsvWriter(writer, config, leaveOpen: true);

        if (options.IncludeMetadataColumns)
        {
            csv.WriteField("_record_id");
            csv.WriteField("_source_url");
            csv.WriteField("_split");
        }

        foreach (var col in columns)
        {
            csv.WriteField(col.Name);
        }
        await csv.NextRecordAsync();

        await foreach (var row in rows.WithCancellation(ct))
        {
            if (options.IncludeMetadataColumns)
            {
                csv.WriteField(row.RecordId.ToString());
                csv.WriteField(row.SourceUrl ?? string.Empty);
                csv.WriteField(row.Split.ToString());
            }

            foreach (var col in columns)
            {
                csv.WriteField(GetValue(row.Values, col.Name) ?? string.Empty);
            }
            await csv.NextRecordAsync();
        }

        await csv.FlushAsync();
        await writer.FlushAsync(ct);
    }

    internal static string? GetValue(IReadOnlyDictionary<string, string?> values, string columnName)
    {
        if (values.TryGetValue(columnName, out var exact))
            return exact;
        foreach (var kv in values)
        {
            if (string.Equals(kv.Key, columnName, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }
}
