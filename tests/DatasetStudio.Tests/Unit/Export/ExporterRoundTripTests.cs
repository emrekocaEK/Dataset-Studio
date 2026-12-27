using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using CsvHelper;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Export;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace DatasetStudio.Tests.Unit.Export;

public sealed class ExporterRoundTripTests
{
    private static readonly IReadOnlyList<ColumnDefinition> SampleColumns =
    [
        new() { Name = "title", DataType = ColumnDataType.Text },
        new() { Name = "count", DataType = ColumnDataType.Integer },
        new() { Name = "price", DataType = ColumnDataType.Decimal },
        new() { Name = "active", DataType = ColumnDataType.Boolean },
        new() { Name = "created", DataType = ColumnDataType.Date }
    ];

    private static readonly Guid Row1Id = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Row2Id = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static async IAsyncEnumerable<ExportRow> SampleRowsAsync()
    {
        yield return new ExportRow(
            Row1Id,
            "https://example.com/1",
            DataSplit.Train,
            new Dictionary<string, string?>
            {
                ["title"] = "İstanbul, \"Özel\" Ürün",
                ["count"] = "1.234",
                ["price"] = "₺99,50",
                ["active"] = "evet",
                ["created"] = "15.03.2024"
            });

        yield return new ExportRow(
            Row2Id,
            null,
            DataSplit.Test,
            new Dictionary<string, string?>
            {
                ["title"] = "Şeker",
                ["count"] = null,
                ["price"] = "12.5",
                ["active"] = "hayır",
                ["created"] = "2024-04-01"
            });

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ExportRow> EmptyRowsAsync()
    {
        await Task.CompletedTask;
        yield break;
    }

    [Fact]
    public async Task CsvExporter_WritesUtf8BomAndRoundTripsWithCsvHelper()
    {
        var exporter = new CsvExporter();
        using var ms = new MemoryStream();
        await exporter.WriteAsync(SampleRowsAsync(), SampleColumns, new ExportWriteOptions(IncludeMetadataColumns: true), ms);

        var bytes = ms.ToArray();
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        ms.Position = 0;
        using var reader = new StreamReader(ms, new UTF8Encoding(true), detectEncodingFromByteOrderMarks: true);
        using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
        Assert.True(await csv.ReadAsync());
        csv.ReadHeader();
        Assert.NotNull(csv.HeaderRecord);
        Assert.Equal(["_record_id", "_source_url", "_split", "title", "count", "price", "active", "created"], csv.HeaderRecord);

        Assert.True(await csv.ReadAsync());
        Assert.Equal(Row1Id.ToString(), csv.GetField("_record_id"));
        Assert.Equal("Train", csv.GetField("_split"));
        Assert.Equal("İstanbul, \"Özel\" Ürün", csv.GetField("title"));

        Assert.True(await csv.ReadAsync());
        Assert.Equal("Şeker", csv.GetField("title"));
        Assert.Equal(string.Empty, csv.GetField("count"));
        Assert.False(await csv.ReadAsync());
    }

    [Fact]
    public async Task JsonlExporter_WritesUtf8NoBomAndRoundTripsLines()
    {
        var exporter = new JsonlExporter();
        using var ms = new MemoryStream();
        await exporter.WriteAsync(SampleRowsAsync(), SampleColumns, new ExportWriteOptions(IncludeMetadataColumns: true), ms);

        var bytes = ms.ToArray();
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("İstanbul", text); // UnsafeRelaxedJsonEscaping preserves Turkish chars
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        using var doc1 = JsonDocument.Parse(lines[0]);
        Assert.Equal(Row1Id.ToString(), doc1.RootElement.GetProperty("_record_id").GetString());
        Assert.Equal("İstanbul, \"Özel\" Ürün", doc1.RootElement.GetProperty("title").GetString());

        using var doc2 = JsonDocument.Parse(lines[1]);
        Assert.Equal(JsonValueKind.Null, doc2.RootElement.GetProperty("_source_url").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc2.RootElement.GetProperty("count").ValueKind);
        Assert.Equal("Şeker", doc2.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task XlsxExporter_WritesTypedCellsStylesAndRoundTripsWithClosedXml()
    {
        var exporter = new XlsxExporter();
        using var nonSeekable = new NonSeekableWriteStream();
        await exporter.WriteAsync(
            SampleRowsAsync(),
            SampleColumns,
            new ExportWriteOptions(IncludeMetadataColumns: true, SheetName: "Ürünler/2024:Test"),
            nonSeekable);

        using var readStream = new MemoryStream(nonSeekable.ToArray());
        using var wb = new XLWorkbook(readStream);
        var ws = wb.Worksheets.Single();
        Assert.Equal("Ürünler2024Test", ws.Name);
        Assert.True(ws.Cell(1, 1).Style.Font.Bold);
        Assert.Equal(1, ws.SheetView.SplitRow);
        Assert.True(ws.AutoFilter.IsEnabled);

        Assert.Equal("_record_id", ws.Cell(1, 1).GetString());
        Assert.Equal("title", ws.Cell(1, 4).GetString());
        Assert.Equal("İstanbul, \"Özel\" Ürün", ws.Cell(2, 4).GetString());
        Assert.Equal(1234L, (long)ws.Cell(2, 5).GetDouble());
        Assert.Equal(99.5, ws.Cell(2, 6).GetDouble(), 4);
        Assert.True(ws.Cell(2, 7).GetBoolean());
        Assert.Equal(new DateTime(2024, 3, 15), ws.Cell(2, 8).GetDateTime());

        Assert.True(ws.Cell(3, 5).IsEmpty());
        Assert.False(ws.Cell(3, 7).GetBoolean());
    }

    [Fact]
    public async Task ParquetExporter_WritesTypedSchemaAndRoundTripsWithParquetNet()
    {
        var exporter = new ParquetExporter();
        using var nonSeekable = new NonSeekableWriteStream();
        await exporter.WriteAsync(
            SampleRowsAsync(),
            SampleColumns,
            new ExportWriteOptions(IncludeMetadataColumns: true),
            nonSeekable);

        using var readStream = new MemoryStream(nonSeekable.ToArray());
        using var reader = await ParquetReader.CreateAsync(readStream);

        Assert.Equal(1, reader.RowGroupCount);
        var fields = reader.Schema.GetDataFields();
        Assert.Equal(["_record_id", "_source_url", "_split", "title", "count", "price", "active", "created"], fields.Select(f => f.Name));

        using var rg = reader.OpenRowGroupReader(0);
        var ids = (string?[])(await rg.ReadColumnAsync(fields[0])).Data;
        var urls = (string?[])(await rg.ReadColumnAsync(fields[1])).Data;
        var titles = (string?[])(await rg.ReadColumnAsync(fields[3])).Data;
        var counts = (long?[])(await rg.ReadColumnAsync(fields[4])).Data;
        var prices = (double?[])(await rg.ReadColumnAsync(fields[5])).Data;
        var actives = (bool?[])(await rg.ReadColumnAsync(fields[6])).Data;

        Assert.Equal(Row1Id.ToString(), ids[0]);
        Assert.Null(urls[1]);
        Assert.Equal("İstanbul, \"Özel\" Ürün", titles[0]);
        Assert.Equal(1234L, counts[0]);
        Assert.Null(counts[1]);
        Assert.Equal(99.5, prices[0]!.Value, 4);
        Assert.Equal(12.5, prices[1]!.Value, 4);
        Assert.True(actives[0]);
        Assert.False(actives[1]);
    }

    [Fact]
    public async Task ParquetExporter_HandlesEmptyRows()
    {
        var exporter = new ParquetExporter();
        using var ms = new MemoryStream();
        await exporter.WriteAsync(EmptyRowsAsync(), SampleColumns, new ExportWriteOptions(), ms);

        Assert.True(ms.Length > 0);
        ms.Position = 0;
        using var reader = await ParquetReader.CreateAsync(ms);
        Assert.Equal(0, reader.RowGroupCount);
        Assert.Equal(5, reader.Schema.GetDataFields().Length);
    }

    private sealed class NonSeekableWriteStream : Stream
    {
        private readonly MemoryStream _inner = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public byte[] ToArray() => _inner.ToArray();
    }
}
