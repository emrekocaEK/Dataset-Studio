using System.Globalization;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace DatasetStudio.Infrastructure.Export;

public sealed class ParquetExporter : IDatasetExporter
{
    private const int RowGroupSize = 10_000;

    public ExportFormat Format => ExportFormat.Parquet;
    public string Extension => ".parquet";
    public string ContentType => "application/octet-stream";

    public async Task WriteAsync(
        IAsyncEnumerable<ExportRow> rows,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        Stream output,
        CancellationToken ct = default)
    {
        var fields = new List<DataField>(columns.Count + (options.IncludeMetadataColumns ? 3 : 0));
        if (options.IncludeMetadataColumns)
        {
            fields.Add(new DataField<string?>("_record_id"));
            fields.Add(new DataField<string?>("_source_url"));
            fields.Add(new DataField<string?>("_split"));
        }

        foreach (var col in columns)
        {
            fields.Add(col.DataType switch
            {
                ColumnDataType.Integer => new DataField<long?>(col.Name),
                ColumnDataType.Decimal => new DataField<double?>(col.Name),
                ColumnDataType.Boolean => new DataField<bool?>(col.Name),
                _ => new DataField<string?>(col.Name)
            });
        }

        var schema = new ParquetSchema(fields);
        var batch = new List<ExportRow>(Math.Min(RowGroupSize, 1024));

        if (output.CanSeek)
        {
            await WriteToSeekableStreamAsync(rows, columns, options, schema, fields, batch, output, ct);
            await output.FlushAsync(ct);
        }
        else
        {
            using var ms = new MemoryStream();
            await WriteToSeekableStreamAsync(rows, columns, options, schema, fields, batch, ms, ct);
            ms.Position = 0;
            await ms.CopyToAsync(output, ct);
            await output.FlushAsync(ct);
        }
    }

    private static async Task WriteToSeekableStreamAsync(
        IAsyncEnumerable<ExportRow> rows,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        ParquetSchema schema,
        List<DataField> fields,
        List<ExportRow> batch,
        Stream target,
        CancellationToken ct)
    {
        using var writer = await ParquetWriter.CreateAsync(schema, target, cancellationToken: ct);

        await foreach (var row in rows.WithCancellation(ct))
        {
            batch.Add(row);
            if (batch.Count >= RowGroupSize)
            {
                await WriteRowGroupAsync(writer, columns, options, fields, batch, ct);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            await WriteRowGroupAsync(writer, columns, options, fields, batch, ct);
            batch.Clear();
        }
    }

    private static async Task WriteRowGroupAsync(
        ParquetWriter writer,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        List<DataField> fields,
        List<ExportRow> batch,
        CancellationToken ct)
    {
        using var groupWriter = writer.CreateRowGroup();
        var count = batch.Count;
        var fieldIdx = 0;

        if (options.IncludeMetadataColumns)
        {
            var ids = new string?[count];
            var urls = new string?[count];
            var splits = new string?[count];

            for (var i = 0; i < count; i++)
            {
                ids[i] = batch[i].RecordId.ToString();
                urls[i] = batch[i].SourceUrl;
                splits[i] = batch[i].Split.ToString();
            }

            await groupWriter.WriteColumnAsync(new DataColumn(fields[fieldIdx++], ids), ct);
            await groupWriter.WriteColumnAsync(new DataColumn(fields[fieldIdx++], urls), ct);
            await groupWriter.WriteColumnAsync(new DataColumn(fields[fieldIdx++], splits), ct);
        }

        foreach (var col in columns)
        {
            var field = fields[fieldIdx++];
            switch (col.DataType)
            {
                case ColumnDataType.Integer:
                {
                    var data = new long?[count];
                    for (var i = 0; i < count; i++)
                    {
                        var raw = CsvExporter.GetValue(batch[i].Values, col.Name);
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        var (ok, coerced) = ValueCoercer.Coerce(raw, ColumnDataType.Integer);
                        if (ok && long.TryParse(coerced, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                            data[i] = v;
                    }
                    await groupWriter.WriteColumnAsync(new DataColumn(field, data), ct);
                    break;
                }

                case ColumnDataType.Decimal:
                {
                    var data = new double?[count];
                    for (var i = 0; i < count; i++)
                    {
                        var raw = CsvExporter.GetValue(batch[i].Values, col.Name);
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        var (ok, coerced) = ValueCoercer.Coerce(raw, ColumnDataType.Decimal);
                        if (ok && double.TryParse(coerced, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                            data[i] = v;
                    }
                    await groupWriter.WriteColumnAsync(new DataColumn(field, data), ct);
                    break;
                }

                case ColumnDataType.Boolean:
                {
                    var data = new bool?[count];
                    for (var i = 0; i < count; i++)
                    {
                        var raw = CsvExporter.GetValue(batch[i].Values, col.Name);
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        var (ok, coerced) = ValueCoercer.Coerce(raw, ColumnDataType.Boolean);
                        if (ok && bool.TryParse(coerced, out var v))
                            data[i] = v;
                    }
                    await groupWriter.WriteColumnAsync(new DataColumn(field, data), ct);
                    break;
                }

                default:
                {
                    var data = new string?[count];
                    for (var i = 0; i < count; i++)
                    {
                        data[i] = CsvExporter.GetValue(batch[i].Values, col.Name);
                    }
                    await groupWriter.WriteColumnAsync(new DataColumn(field, data), ct);
                    break;
                }
            }
        }
    }
}
