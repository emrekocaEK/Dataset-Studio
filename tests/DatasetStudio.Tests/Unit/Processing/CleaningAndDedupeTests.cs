using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Tests.Unit.Processing;

public sealed class CleaningAndDedupeTests
{
    private static ProcessingRecord MakeRec(Guid id, params (string Key, string? Value)[] pairs)
    {
        var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (k, v) in pairs)
            dict[k] = v;
        return new ProcessingRecord
        {
            Id = id,
            Values = dict,
            ContentHash = RecordData.ComputeContentHash(dict)
        };
    }

    [Fact]
    public void DuplicateDetector_FindsExactKeyAndFuzzyDuplicates()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var id4 = Guid.NewGuid();

        var records = new List<ProcessingRecord>
        {
            MakeRec(id1, ("title", "İstanbul Çay Evi!"), ("price", "100")),
            MakeRec(id2, ("title", "İstanbul Çay Evi!"), ("price", "100")),
            MakeRec(id3, ("title", "istanbul   cay-evi"), ("price", "200")),
            MakeRec(id4, ("title", "Ankara Kahve"), ("price", "100"))
        };

        var exactAll = DuplicateDetector.Find(records, null, fuzzy: false);
        Assert.Single(exactAll);
        Assert.Equal(id1, exactAll[id2]);

        var exactByPrice = DuplicateDetector.Find(records, ["price"], fuzzy: false);
        Assert.Equal(2, exactByPrice.Count);
        Assert.Equal(id1, exactByPrice[id2]);
        Assert.Equal(id1, exactByPrice[id4]);

        var fuzzyByTitle = DuplicateDetector.Find(records, ["title"], fuzzy: true);
        Assert.Equal(2, fuzzyByTitle.Count);
        Assert.Equal(id1, fuzzyByTitle[id2]);
        Assert.Equal(id1, fuzzyByTitle[id3]);
    }

    [Theory]
    [InlineData("equals", "alpha", null, "keep", 1)]
    [InlineData("equals", "alpha", null, "remove", 3)]
    [InlineData("notEquals", "alpha", null, "keep", 3)]
    [InlineData("contains", "lp", null, "keep", 1)]
    [InlineData("notContains", "lp", null, "keep", 3)]
    [InlineData("startsWith", "be", null, "keep", 1)]
    [InlineData("endsWith", "ma", null, "keep", 1)]
    [InlineData("regex", "^(alpha|gamma)$", null, "keep", 2)]
    [InlineData("isEmpty", null, null, "keep", 1)]
    [InlineData("isNotEmpty", null, null, "keep", 3)]
    [InlineData("inList", "alpha, beta", null, "keep", 2)]
    public void CleaningEngine_SupportsStringAndNullFilters(
        string op, string? val, string? val2, string mode, int expectedKept)
    {
        var cols = new List<ColumnDefinition> { new() { Name = "name", DataType = ColumnDataType.Text } };
        var recs = new List<ProcessingRecord>
        {
            MakeRec(Guid.NewGuid(), ("name", "Alpha")),
            MakeRec(Guid.NewGuid(), ("name", "Beta")),
            MakeRec(Guid.NewGuid(), ("name", "Gamma")),
            MakeRec(Guid.NewGuid(), ("name", null))
        };

        var step = new CleaningStep { Kind = "filter", Column = "name", Operation = op, Value = val, Value2 = val2, Mode = mode };
        var outcome = CleaningEngine.Run(recs, [step], cols);

        Assert.Equal(expectedKept, outcome.Kept.Count);
        Assert.Equal(recs.Count - expectedKept, outcome.RemovedIds.Count);
        Assert.Equal(recs.Count, outcome.Rows.Count);
    }

    [Theory]
    [InlineData("gt", "20", null, 2)]
    [InlineData("gte", "20", null, 3)]
    [InlineData("lt", "30", null, 2)]
    [InlineData("lte", "30", null, 3)]
    [InlineData("between", "15", "35", 2)]
    public void CleaningEngine_SupportsNumericComparisonFilters(
        string op, string val, string? val2, int expectedKept)
    {
        var cols = new List<ColumnDefinition> { new() { Name = "score", DataType = ColumnDataType.Decimal } };
        var recs = new List<ProcessingRecord>
        {
            MakeRec(Guid.NewGuid(), ("score", "10")),
            MakeRec(Guid.NewGuid(), ("score", "20")),
            MakeRec(Guid.NewGuid(), ("score", "30")),
            MakeRec(Guid.NewGuid(), ("score", "40"))
        };

        var outcome = CleaningEngine.Run(recs,
            [new CleaningStep { Kind = "filter", Column = "score", Operation = op, Value = val, Value2 = val2, Mode = "keep" }],
            cols);

        Assert.Equal(expectedKept, outcome.Kept.Count);
    }

    [Fact]
    public void CleaningEngine_SupportsAllTransformOperations()
    {
        var id = Guid.NewGuid();
        var cols = new List<ColumnDefinition>
        {
            new() { Name = "title", DataType = ColumnDataType.Text },
            new() { Name = "date", DataType = ColumnDataType.Date },
            new() { Name = "price", DataType = ColumnDataType.Decimal },
            new() { Name = "tag", DataType = ColumnDataType.Text }
        };

        var rec = MakeRec(id,
            ("title", "  <b>hello   WORLD</b> &amp; friends  "),
            ("date", "15.03.2024"),
            ("price", "₺1.234,50"),
            ("tag", "N/A"));

        var steps = new List<CleaningStep>
        {
            new() { Kind = "transform", Column = "title", Operation = "trim" },
            new() { Kind = "transform", Column = "title", Operation = "stripHtml" },
            new() { Kind = "transform", Column = "title", Operation = "normalizeWhitespace" },
            new() { Kind = "transform", Column = "title", Operation = "lower" },
            new() { Kind = "transform", Column = "title", Operation = "replace", Value = "friends", Value2 = "all" },
            new() { Kind = "transform", Column = "title", Operation = "regexReplace", Value = @"\s+&\s+", Value2 = " and " },
            new() { Kind = "transform", Column = "title", Operation = "titleCase" },
            new() { Kind = "transform", Column = "title", Operation = "upper" },
            new() { Kind = "transform", Column = "date", Operation = "normalizeDate" },
            new() { Kind = "transform", Column = "price", Operation = "castType", Value = "Decimal" },
            new() { Kind = "transform", Column = "tag", Operation = "setNull", Value = "n/a" }
        };

        var outcome = CleaningEngine.Run([rec], steps, cols);

        Assert.Single(outcome.Kept);
        Assert.Contains(id, outcome.ModifiedIds);
        var kept = outcome.Kept[0];
        Assert.Equal("HELLO WORLD AND ALL", kept.Values["title"]);
        Assert.Equal("2024-03-15", kept.Values["date"]);
        Assert.Equal("1234.50", kept.Values["price"]);
        Assert.Null(kept.Values["tag"]);
        Assert.NotEqual(rec.ContentHash, kept.ContentHash);
        Assert.Equal(RecordData.ComputeContentHash(kept.Values), kept.ContentHash);

        var row = Assert.Single(outcome.Rows);
        Assert.Equal("modify", row.Action);
        Assert.Equal(4, row.ChangedColumns.Count);
        Assert.Equal("  <b>hello   WORLD</b> &amp; friends  ", row.Before["title"]);
        Assert.Equal("HELLO WORLD AND ALL", row.After["title"]);
    }

    [Fact]
    public void CleaningEngine_SupportsFillMissingConstantMeanMedianMode()
    {
        var cols = new List<ColumnDefinition>
        {
            new() { Name = "meanCol", DataType = ColumnDataType.Decimal },
            new() { Name = "medianCol", DataType = ColumnDataType.Decimal },
            new() { Name = "modeCol", DataType = ColumnDataType.Category },
            new() { Name = "constCol", DataType = ColumnDataType.Text }
        };

        var recs = new List<ProcessingRecord>
        {
            MakeRec(Guid.NewGuid(), ("meanCol", "10"), ("medianCol", "1"), ("modeCol", "red"), ("constCol", null)),
            MakeRec(Guid.NewGuid(), ("meanCol", "20"), ("medianCol", "2"), ("modeCol", "blue"), ("constCol", "ok")),
            MakeRec(Guid.NewGuid(), ("meanCol", "30"), ("medianCol", "100"), ("modeCol", "red"), ("constCol", "  ")),
            MakeRec(Guid.NewGuid(), ("meanCol", null), ("medianCol", null), ("modeCol", null), ("constCol", "keep"))
        };

        var steps = new List<CleaningStep>
        {
            new() { Kind = "transform", Column = "meanCol", Operation = "fillMissing", Mode = "mean" },
            new() { Kind = "transform", Column = "medianCol", Operation = "fillMissing", Mode = "median" },
            new() { Kind = "transform", Column = "modeCol", Operation = "fillMissing", Mode = "mode" },
            new() { Kind = "transform", Column = "constCol", Operation = "fillMissing", Mode = "constant", Value = "unknown" }
        };

        var outcome = CleaningEngine.Run(recs, steps, cols);

        Assert.Equal("20", outcome.Kept[3].Values["meanCol"]);
        Assert.Equal("2", outcome.Kept[3].Values["medianCol"]);
        Assert.Equal("red", outcome.Kept[3].Values["modeCol"]);
        Assert.Equal("unknown", outcome.Kept[0].Values["constCol"]);
        Assert.Equal("unknown", outcome.Kept[2].Values["constCol"]);
    }

    [Fact]
    public void CleaningEngine_DedupeStepMarksDuplicatesAndRemovesThem()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        var recs = new List<ProcessingRecord>
        {
            MakeRec(id1, ("title", "Café Latte")),
            MakeRec(id2, ("title", "cafe   latte!")),
            MakeRec(id3, ("title", "Espresso"))
        };

        var outcome = CleaningEngine.Run(
            recs,
            [new CleaningStep { Kind = "dedupe", KeyColumns = ["title"], Fuzzy = true }],
            [new ColumnDefinition { Name = "title", DataType = ColumnDataType.Text }]);

        Assert.Equal(2, outcome.Kept.Count);
        Assert.Single(outcome.DuplicateOf);
        Assert.Equal(id1, outcome.DuplicateOf[id2]);
        Assert.Equal("keep", outcome.Rows[0].Action);
        Assert.Equal("duplicate", outcome.Rows[1].Action);
        Assert.Equal("keep", outcome.Rows[2].Action);
    }
}
