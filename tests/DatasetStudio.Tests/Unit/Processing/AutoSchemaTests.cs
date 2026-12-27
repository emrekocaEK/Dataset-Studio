using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Export;
using DatasetStudio.Infrastructure.Extraction;
using DatasetStudio.Infrastructure.Parsing;
using Microsoft.Extensions.Logging.Abstractions;

namespace DatasetStudio.Tests.Unit.Processing;

public sealed class AutoSchemaTests
{
    [Fact]
    public void ColumnNameSanitizer_FoldsTurkish_AndDeduplicates()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Equal("hasta_yasi", ColumnNameSanitizer.ToIdentifier("Hasta Yaşı", used));
        Assert.Equal("hasta_yasi_2", ColumnNameSanitizer.ToIdentifier("Hasta Yaşı", used));
        Assert.Equal("col_123_ornek", ColumnNameSanitizer.ToIdentifier("123 Örnek!", used));
        Assert.Equal("turkce_ozet_cagri", ColumnNameSanitizer.ToIdentifier("Türkçe Özet / Çağrı", used));
        Assert.Equal("col", ColumnNameSanitizer.ToIdentifier("!!!", used));
        Assert.Equal("Hasta Yaşı", ColumnNameSanitizer.ToDisplayName("  Hasta   Yaşı ", "hasta_yasi"));
    }

    [Fact]
    public void ColumnTypeInferrer_DetectsTypesAccurately()
    {
        Assert.Equal(ColumnDataType.Integer, ColumnTypeInferrer.InferType(["10", "20", "30", "1.200"]));
        Assert.Equal(ColumnDataType.Integer, ColumnTypeInferrer.InferType(["0", "1", "2", "3"]));
        Assert.Equal(ColumnDataType.Decimal, ColumnTypeInferrer.InferType(["12.5", "18.9", "100.25"]));
        Assert.Equal(ColumnDataType.Boolean, ColumnTypeInferrer.InferType(["evet", "hayır", "evet", "hayır"]));
        Assert.Equal(ColumnDataType.Boolean, ColumnTypeInferrer.InferType(["0", "1", "0", "1", "1"]));
        Assert.Equal(ColumnDataType.Date, ColumnTypeInferrer.InferType(["2025-01-10", "2025-02-20", "2024-11-05"]));
        Assert.Equal(ColumnDataType.Email, ColumnTypeInferrer.InferType(["a@example.com", "b@test.org"]));
        Assert.Equal(ColumnDataType.Url, ColumnTypeInferrer.InferType(["https://example.com/a", "http://test.org/b"]));
        Assert.Equal(ColumnDataType.Text, ColumnTypeInferrer.InferType(["Benign", "Malignant", "Unknown"]));
    }

    [Fact]
    public void DocumentTypeDetector_DetectsParquet_AndSniffsPlainTextCsv()
    {
        var detector = new DocumentTypeDetector();

        var parquetMagic = Encoding.ASCII.GetBytes("PAR1\x00\x00\x00\x00");
        Assert.Equal(DocumentKind.Parquet, detector.Detect("https://example.com/file", "application/octet-stream", parquetMagic));

        var rawCsvBytes = Encoding.UTF8.GetBytes("id,diagnosis,radius_mean\n1,M,17.99\n2,B,13.54\n");
        Assert.Equal(DocumentKind.Csv, detector.Detect("https://raw.githubusercontent.com/org/repo/main/data", "text/plain; charset=utf-8", rawCsvBytes));
    }

    [Fact]
    public void JsonParser_UnwrapsHuggingFaceRowsEndpoint()
    {
        const string json = """
        {
          "features": [{"name": "id"}, {"name": "diagnosis"}],
          "rows": [
            {"row_idx": 0, "row": {"id": 842302, "diagnosis": "M", "radius_mean": 17.99}},
            {"row_idx": 1, "row": {"id": 842517, "diagnosis": "B", "radius_mean": 12.10}}
          ]
        }
        """;

        var parser = new JsonParser();
        var doc = parser.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Single(doc.Tables);
        Assert.Equal(["id", "diagnosis", "radius_mean"], doc.Tables[0].Headers);
        Assert.Equal(2, doc.Tables[0].Rows.Count);
        Assert.Equal("M", doc.Tables[0].Rows[0][1]);
    }

    [Fact]
    public async Task ParquetParser_RoundTrips_ParquetExporter()
    {
        var cols = new List<ColumnDefinition>
        {
            new() { Name = "id", DisplayName = "ID", DataType = ColumnDataType.Integer },
            new() { Name = "diagnosis", DisplayName = "Diagnosis", DataType = ColumnDataType.Text },
            new() { Name = "radius_mean", DisplayName = "Radius Mean", DataType = ColumnDataType.Decimal }
        };

        var rows = new List<ExportRow>
        {
            new(Guid.NewGuid(), "https://example.com", DataSplit.None, new Dictionary<string, string?> { ["id"] = "1", ["diagnosis"] = "M", ["radius_mean"] = "17.99" }),
            new(Guid.NewGuid(), "https://example.com", DataSplit.None, new Dictionary<string, string?> { ["id"] = "2", ["diagnosis"] = "B", ["radius_mean"] = "11.42" })
        };

        var exporter = new ParquetExporter();
        using var ms = new MemoryStream();
        await exporter.WriteAsync(ToAsync(rows), cols, new ExportWriteOptions(false), ms);

        var parser = new ParquetParser();
        var doc = parser.Parse(ms.ToArray());

        Assert.Single(doc.Tables);
        Assert.Equal(["id", "diagnosis", "radius_mean"], doc.Tables[0].Headers);
        Assert.Equal(2, doc.Tables[0].Rows.Count);
        Assert.Equal("M", doc.Tables[0].Rows[0][1]);
    }

    [Fact]
    public async Task RecordExtractor_AutoSchema_DiscoversColumnsAndTypesFromCsv()
    {
        var doc = new ParsedDocument
        {
            Kind = DocumentKind.Csv,
            Tables =
            [
                new ParsedTable
                {
                    Headers = ["Hasta ID", "Tanı", "Yaş", "Ortalama"],
                    Rows =
                    [
                        ["101", "Benign", "45", "12.4"],
                        ["102", "Malignant", "61", "18.9"]
                    ]
                }
            ]
        };

        var extractor = new RecordExtractor(new NoOpAiProvider(), NullLogger<RecordExtractor>.Instance);
        var ctx = new ExtractionContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "https://example.com/cancer.csv", "cancer", new ResearchOptions { AutoSchema = true, UseAiExtraction = false });

        var extracted = await extractor.ExtractAsync(doc, [], ctx);

        Assert.Equal(2, extracted.Count);
        Assert.NotNull(extracted[0].DiscoveredColumns);
        Assert.Equal(4, extracted[0].DiscoveredColumns!.Count);
        Assert.Equal(ColumnDataType.Integer, extracted[0].DiscoveredColumns!.First(c => c.Name == "hasta_id").DataType);
        Assert.Equal(ColumnDataType.Text, extracted[0].DiscoveredColumns!.First(c => c.Name == "tani").DataType);
        Assert.Equal(ColumnDataType.Integer, extracted[0].DiscoveredColumns!.First(c => c.Name == "yas").DataType);
        Assert.Equal(ColumnDataType.Decimal, extracted[0].DiscoveredColumns!.First(c => c.Name == "ortalama").DataType);
    }

    [Fact]
    public void DomainValidators_AllowsEmptyColumnsWhenConfigured()
    {
        Assert.Empty(DomainValidators.ValidateColumns([], allowEmpty: true));
        Assert.NotEmpty(DomainValidators.ValidateColumns([], allowEmpty: false));
    }

    private static async IAsyncEnumerable<ExportRow> ToAsync(IEnumerable<ExportRow> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.CompletedTask;
        }
    }

    private sealed class NoOpAiProvider : IAiExtractionProvider
    {
        public Task<AiExtractionResult> ExtractRecordsAsync(string content, IReadOnlyList<ColumnDefinition> columns, AiExtractionContext context, CancellationToken ct = default)
            => Task.FromResult(new AiExtractionResult(false, [], 0, 0, "Disabled", "ProviderNotConfigured"));

        public Task<AiExtractionResult> ExtractAutoSchemaRecordsAsync(string content, AiExtractionContext context, CancellationToken ct = default)
            => Task.FromResult(new AiExtractionResult(false, [], 0, 0, "Disabled", "ProviderNotConfigured"));

        public Task<IReadOnlyList<string>> ExpandDatasetQueriesAsync(string topic, Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<Dictionary<string, string>?> MapHeadersAsync(IReadOnlyList<string> sourceHeaders, IReadOnlyList<ColumnDefinition> targetColumns, AiExtractionContext context, CancellationToken ct = default)
            => Task.FromResult<Dictionary<string, string>?>(null);

        public Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default)
            => Task.FromResult((false, (string?)"Disabled"));
    }
}
