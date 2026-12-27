using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Export;

public sealed class JsonlExporter : IDatasetExporter
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public ExportFormat Format => ExportFormat.Jsonl;
    public string Extension => ".jsonl";
    public string ContentType => "application/x-ndjson; charset=utf-8";

    public async Task WriteAsync(
        IAsyncEnumerable<ExportRow> rows,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        Stream output,
        CancellationToken ct = default)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16 * 1024, leaveOpen: true)
        {
            NewLine = "\n"
        };

        using var buffer = new MemoryStream();

        await foreach (var row in rows.WithCancellation(ct))
        {
            buffer.SetLength(0);
            await using (var json = new Utf8JsonWriter(buffer, WriterOptions))
            {
                json.WriteStartObject();

                if (options.IncludeMetadataColumns)
                {
                    json.WriteString("_record_id", row.RecordId.ToString());
                    if (row.SourceUrl is null)
                        json.WriteNull("_source_url");
                    else
                        json.WriteString("_source_url", row.SourceUrl);
                    json.WriteString("_split", row.Split.ToString());
                }

                foreach (var col in columns)
                {
                    var val = CsvExporter.GetValue(row.Values, col.Name);
                    if (val is null)
                        json.WriteNull(col.Name);
                    else
                        json.WriteString(col.Name, val);
                }

                json.WriteEndObject();
            }

            var line = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            await writer.WriteLineAsync(line.AsMemory(), ct);
        }

        await writer.FlushAsync(ct);
    }
}
