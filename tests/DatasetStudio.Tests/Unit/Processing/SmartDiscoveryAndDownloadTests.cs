using System.IO.Compression;
using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Connectors;
using DatasetStudio.Infrastructure.Parsing;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace DatasetStudio.Tests.Unit.Processing;

public sealed class SmartDiscoveryAndDownloadTests
{
    [Fact]
    public void DatasetCanonicalizer_DeduplicatesSameDatasetAcrossUrlsAndMirrors()
    {
        var hf1 = new DatasetCandidateInfo(
            DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.HuggingFace, null, "https://huggingface.co/datasets/scikit-learn/adult-census-income"),
            DiscoveryMethod.HuggingFace, "scikit-learn/adult-census-income", "Adult Census Income",
            "https://huggingface.co/datasets/scikit-learn/adult-census-income", null, "Census income dataset",
            DatasetModality.Tabular, DocumentKind.Parquet, 529606, 32561,
            [new ColumnDefinition { Name = "age" }],
            [new DatasetCandidateFile("default/train/0000.parquet", "https://example.com/0.parquet", DocumentKind.Parquet, "train", 529606)],
            [], [], "cc0-1.0", false);

        var hf2 = hf1 with
        {
            CanonicalKey = DatasetCanonicalizer.BuildCanonicalKey(DiscoveryMethod.HuggingFace, null, "https://datasets-server.huggingface.co/api/datasets/scikit-learn/adult-census-income"),
            Files = []
        };

        var mirror = new DatasetCandidateInfo(
            "kaggle:uciml/adult-census-income",
            DiscoveryMethod.Kaggle, "uciml/adult-census-income", "Adult Census Income Dataset",
            "https://www.kaggle.com/datasets/uciml/adult-census-income", null, "Same mirror",
            DatasetModality.Tabular, DocumentKind.Zip, 500000, 32561,
            [], [], [], [], "cc0-1.0", true);

        var deduped = DatasetCanonicalizer.Deduplicate([hf2, mirror, hf1]);
        Assert.Single(deduped);
        Assert.Equal(DiscoveryMethod.HuggingFace, deduped[0].Platform);
        Assert.Single(deduped[0].Files);
    }

    [Fact]
    public void DatasetRelevanceEvaluator_ClassifiesHighPartialAndIrrelevant()
    {
        var reqCols = new List<ColumnDefinition>
        {
            new() { Name = "age", DisplayName = "age" },
            new() { Name = "diagnosis", DisplayName = "diagnosis" }
        };

        var high = new DatasetCandidateInfo(
            "hf:org/breast-cancer", DiscoveryMethod.HuggingFace, "org/breast-cancer", "Breast Cancer Diagnostic Dataset",
            "https://huggingface.co/datasets/org/breast-cancer", "https://example.com/bc.parquet",
            "Clinical breast cancer patient age and diagnosis measurements.",
            DatasetModality.Tabular, DocumentKind.Parquet, 150000, 569,
            [
                new ColumnDefinition { Name = "age" },
                new ColumnDefinition { Name = "diagnosis" },
                new ColumnDefinition { Name = "radius_mean" }
            ],
            [new DatasetCandidateFile("train.parquet", "https://example.com/bc.parquet", DocumentKind.Parquet, "train", 150000)],
            ["tabular", "medical"], [], "cc-by-4.0", false, PopularityHint: 0.8);

        var irrelevant = high with
        {
            CanonicalKey = "hf:org/cat-photos",
            ExternalId = "org/cat-photos",
            Title = "Cute Cat Photos",
            Description = "Collection of funny cat images for fun.",
            Modality = DatasetModality.Image,
            Columns = [],
            Tags = ["modality:image"]
        };

        var noFile = high with { CanonicalKey = "hf:org/empty", Files = [] };

        var evalHigh = DatasetRelevanceEvaluator.Evaluate(high, "meme kanseri", ["breast cancer"], reqCols);
        var evalIrr = DatasetRelevanceEvaluator.Evaluate(irrelevant, "meme kanseri", ["breast cancer"], reqCols);
        var evalNoFile = DatasetRelevanceEvaluator.Evaluate(noFile, "meme kanseri", ["breast cancer"], reqCols);

        Assert.Equal(DatasetRelevance.HighMatch, evalHigh.Relevance);
        Assert.Equal(DatasetRelevance.Irrelevant, evalIrr.Relevance);
        Assert.Equal(DatasetRelevance.Irrelevant, evalNoFile.Relevance);
    }

    [Fact]
    public void CrawlLinkFilter_BlocksNoiseAndGitHubNavigation_AllowsDataLinks()
    {
        var opts = new ResearchOptions();
        var parent = new Uri("https://github.com/org/repo");

        Assert.False(CrawlLinkFilter.ShouldFollow(parent, new Uri("https://github.com/org/repo/pull/42"), opts));
        Assert.False(CrawlLinkFilter.ShouldFollow(parent, new Uri("https://github.com/org/repo/issues/10"), opts));
        Assert.False(CrawlLinkFilter.ShouldFollow(parent, new Uri("https://github.com/org/repo/releases"), opts));
        Assert.False(CrawlLinkFilter.ShouldFollow(parent, new Uri("https://github.com/login"), opts));
        Assert.False(CrawlLinkFilter.ShouldFollow(parent, new Uri("https://github.com/org/repo/tree/main/docs"), opts));
        Assert.True(CrawlLinkFilter.ShouldFollow(parent, new Uri("https://raw.githubusercontent.com/org/repo/main/data/cancer.csv"), opts));
        Assert.True(CrawlLinkFilter.IsDirectDataUrl(new Uri("https://example.com/files/train.parquet")));
    }

    [Fact]
    public async Task ParquetParser_ReadsMoreThan30000RowsWithoutTruncation_AndPreviewCapsAt100()
    {
        const int totalRows = 32_561;
        var ids = Enumerable.Range(1, totalRows).ToArray();
        var labels = Enumerable.Range(1, totalRows).Select(i => i % 2 == 0 ? "high" : "low").ToArray();

        var idField = new DataField<int>("id");
        var labelField = new DataField<string>("income");
        var schema = new ParquetSchema(idField, labelField);

        using var ms = new MemoryStream();
        using (var writer = await ParquetWriter.CreateAsync(schema, ms))
        {
            using var rg = writer.CreateRowGroup();
            await rg.WriteColumnAsync(new DataColumn(idField, ids));
            await rg.WriteColumnAsync(new DataColumn(labelField, labels));
        }

        var bytes = ms.ToArray();
        var parser = new ParquetParser();

        // Full unlimited parse
        var full = parser.Parse(bytes);
        Assert.Single(full.Tables);
        Assert.Equal(totalRows, full.Tables[0].Rows.Count);

        // Preview parse (maxRows: 100)
        ms.Position = 0;
        var preview = await parser.ParseStreamAsync(ms, maxRows: 100);
        Assert.Single(preview.Tables);
        Assert.Equal(100, preview.Tables[0].Rows.Count);

        // Metadata total row count check
        ms.Position = 0;
        Assert.Equal(totalRows, await ParquetParser.GetTotalRowCountAsync(ms));
    }

    [Fact]
    public async Task ZipDatasetUnpacker_ExtractsMultiFileSplitsAndIgnoresMacOsJunk()
    {
        using var zipMs = new MemoryStream();
        using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(archive, "train.csv", "id,name\n1,Alpha\n2,Beta\n3,Gamma\n");
            WriteZipEntry(archive, "test.csv", "id,name\n4,Delta\n");
            WriteZipEntry(archive, "__MACOSX/._train.csv", "garbage");
        }

        zipMs.Position = 0;
        var unpacker = new ZipDatasetUnpacker([new CsvParser()]);
        var entries = await unpacker.UnpackAndParseAsync(zipMs);

        Assert.Equal(2, entries.Count);
        var train = Assert.Single(entries, e => e.EntryPath == "train.csv");
        var test = Assert.Single(entries, e => e.EntryPath == "test.csv");
        Assert.Equal("train", train.SplitHint);
        Assert.Equal(3, train.Document.Tables[0].Rows.Count);
        Assert.Equal("test", test.SplitHint);
        Assert.Single(test.Document.Tables[0].Rows);
    }

    [Fact]
    public void DataQualityValidator_SchemaMapper_And_ValueCoercer_NormalizeWithoutHallucinating()
    {
        var cols = new List<ColumnDefinition>
        {
            new() { Name = "age", DisplayName = "age", DataType = ColumnDataType.Integer },
            new() { Name = "weight", DisplayName = "weight", DataType = ColumnDataType.Decimal },
            new() { Name = "diagnosis", DisplayName = "diagnosis", DataType = ColumnDataType.Text },
            new() { Name = "missing_col", DisplayName = "missing_col", DataType = ColumnDataType.Text }
        };

        var mapping = SchemaMapper.Map(["yas", "kilo", "tani"], cols);
        Assert.Equal("age", mapping["yas"]);
        Assert.Equal("weight", mapping["kilo"]);
        Assert.Equal("diagnosis", mapping["tani"]);

        var (normalized, missing, invalid) = DataQualityValidator.NormalizeAndAudit(
            new Dictionary<string, string?>
            {
                ["age"] = "42",
                ["weight"] = "72.5 kg",
                ["diagnosis"] = "N/A"
            },
            cols);

        Assert.Equal("42", normalized["age"]);
        Assert.Equal("72.5", normalized["weight"]);
        Assert.Null(normalized["diagnosis"]);
        Assert.Null(normalized["missing_col"]);
        Assert.Equal(2, missing);
        Assert.Equal(0, invalid);

        var (okDate, dateVal) = ValueCoercer.Coerce("15 Ocak 2025", ColumnDataType.Date);
        Assert.True(okDate);
        Assert.Equal("2025-01-15", dateVal);

        Assert.True(DataQualityValidator.IsMalformedRow(new Dictionary<string, string?> { ["a"] = "<!DOCTYPE html><html>404</html>" }));
    }

    private static void WriteZipEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
        sw.Write(content);
    }
}
