using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Tests.Unit.Processing;

public sealed class QualityAndSplitAndDomainTests
{
    [Fact]
    public void QualityAnalyzer_ComputesExactMetricsForKnownFixture()
    {
        var cols = new List<ColumnDefinition>
        {
            new() { Name = "name", DisplayName = "Name", DataType = ColumnDataType.Text },
            new() { Name = "amount", DisplayName = "Amount", DataType = ColumnDataType.Decimal }
        };

        var recs = new List<ProcessingRecord>
        {
            new() { Id = Guid.NewGuid(), Values = new() { ["name"] = "A", ["amount"] = "10" } },
            new() { Id = Guid.NewGuid(), Values = new() { ["name"] = "BB", ["amount"] = "12" } },
            new() { Id = Guid.NewGuid(), Values = new() { ["name"] = "BB", ["amount"] = "12" } }, // exact duplicate
            new() { Id = Guid.NewGuid(), Values = new() { ["name"] = "CCC", ["amount"] = "14" } },
            new() { Id = Guid.NewGuid(), Values = new() { ["name"] = null, ["amount"] = "100" } },  // outlier & missing name
            new() { Id = Guid.NewGuid(), Values = new() { ["name"] = "DDDD", ["amount"] = "bad" } } // invalid decimal
        };

        var report = QualityAnalyzer.Analyze(recs, cols, matrixRows: 3);

        Assert.Equal(6, report.RecordCount);
        Assert.Equal(1, report.DuplicateCount);
        Assert.Equal(100.0 / 6.0, report.DuplicatePercent, 6);
        Assert.Equal(100.0 - (100.0 / 6.0), report.UniquenessScore, 6);

        var nameCol = report.Columns[0];
        Assert.Equal(6, nameCol.TotalCount);
        Assert.Equal(1, nameCol.MissingCount);
        Assert.Equal(100.0 / 6.0, nameCol.MissingPercent, 6);
        Assert.Equal(500.0 / 6.0, nameCol.CompletenessPercent, 6);
        Assert.Equal(4, nameCol.DistinctCount);
        Assert.Equal(100.0, nameCol.TypeValidityPercent, 6);
        Assert.Equal(1, nameCol.MinLength);
        Assert.Equal(4, nameCol.MaxLength);
        Assert.Equal((1 + 2 + 2 + 3 + 4) / 5.0, nameCol.AvgLength!.Value, 6);
        Assert.Equal("BB", nameCol.TopValues[0].Value);
        Assert.Equal(2, nameCol.TopValues[0].Count);

        var amtCol = report.Columns[1];
        Assert.Equal(0, amtCol.MissingCount);
        Assert.Equal(100.0, amtCol.CompletenessPercent, 6);
        Assert.Equal(5.0 / 6.0 * 100.0, amtCol.TypeValidityPercent, 6);
        Assert.Equal(10, amtCol.Min!.Value, 6);
        Assert.Equal(100, amtCol.Max!.Value, 6);
        Assert.Equal((10 + 12 + 12 + 14 + 100) / 5.0, amtCol.Mean!.Value, 6);
        Assert.Equal(12, amtCol.Median!.Value, 6);
        // Sorted valid: [10, 12, 12, 14, 100] -> Q1 = 12, Q3 = 14, IQR = 2, upper = 17 -> 100 is outlier
        Assert.Equal(1, amtCol.OutlierCount);

        var expectedCompleteness = ((500.0 / 6.0) + 100.0) / 2.0;
        var expectedValidity = (100.0 + (5.0 / 6.0 * 100.0)) / 2.0;
        var expectedUniqueness = 100.0 - (100.0 / 6.0);
        var expectedOutlierPenalty = 100.0 - (1.0 / 12.0 * 100.0);
        var expectedOverall = 0.4 * expectedCompleteness + 0.3 * expectedValidity + 0.2 * expectedUniqueness + 0.1 * expectedOutlierPenalty;

        Assert.Equal(expectedCompleteness, report.CompletenessScore, 6);
        Assert.Equal(expectedValidity, report.ValidityScore, 6);
        Assert.Equal(expectedUniqueness, report.UniquenessScore, 6);
        Assert.Equal(expectedOutlierPenalty, report.OutlierPenalty, 6);
        Assert.Equal(expectedOverall, report.OverallScore, 6);

        Assert.Equal(3, report.MissingMatrix.Count);
        Assert.All(report.MissingMatrix, row => Assert.Equal(2, row.Count));
        Assert.False(report.MissingMatrix[0][0]);
        Assert.False(report.MissingMatrix[0][1]);
    }

    [Fact]
    public void QualityAnalyzer_EmptyDatasetReturnsZeroOverallScore()
    {
        var cols = new List<ColumnDefinition> { new() { Name = "x", DataType = ColumnDataType.Text } };
        var report = QualityAnalyzer.Analyze([], cols);
        Assert.Equal(0, report.RecordCount);
        Assert.Equal(0, report.OverallScore);
        Assert.Empty(report.MissingMatrix);
    }

    [Fact]
    public void DatasetSplitter_IsDeterministicRespectsRatiosAndStratifies()
    {
        var records = Enumerable.Range(0, 100)
            .Select(i => new ProcessingRecord
            {
                Id = Guid.NewGuid(),
                Values = new() { ["cat"] = i < 60 ? "A" : i < 90 ? "b" : null }
            })
            .ToList();

        var split1 = DatasetSplitter.Assign(records, 0.7, 0.2, 0.1, seed: 42, stratifyColumn: null);
        var split2 = DatasetSplitter.Assign(records, 0.7, 0.2, 0.1, seed: 42, stratifyColumn: null);
        var split3 = DatasetSplitter.Assign(records, 0.7, 0.2, 0.1, seed: 99, stratifyColumn: null);

        Assert.Equal(100, split1.Count);
        Assert.Equal(70, split1.Values.Count(s => s == DataSplit.Train));
        Assert.Equal(20, split1.Values.Count(s => s == DataSplit.Validation));
        Assert.Equal(10, split1.Values.Count(s => s == DataSplit.Test));
        Assert.All(records, r => Assert.Equal(split1[r.Id], split2[r.Id]));
        Assert.Contains(records, r => split1[r.Id] != split3[r.Id]);

        var strat = DatasetSplitter.Assign(records, 0.7, 0.2, 0.1, seed: 42, stratifyColumn: "cat");
        var groupA = records.Take(60).Select(r => strat[r.Id]).ToList();
        var groupB = records.Skip(60).Take(30).Select(r => strat[r.Id]).ToList();
        var groupMissing = records.Skip(90).Take(10).Select(r => strat[r.Id]).ToList();

        Assert.Equal(42, groupA.Count(s => s == DataSplit.Train));
        Assert.Equal(12, groupA.Count(s => s == DataSplit.Validation));
        Assert.Equal(6, groupA.Count(s => s == DataSplit.Test));
        Assert.Equal(21, groupB.Count(s => s == DataSplit.Train));
        Assert.Equal(6, groupB.Count(s => s == DataSplit.Validation));
        Assert.Equal(3, groupB.Count(s => s == DataSplit.Test));
        Assert.Equal(7, groupMissing.Count(s => s == DataSplit.Train));
        Assert.Equal(2, groupMissing.Count(s => s == DataSplit.Validation));
        Assert.Equal(1, groupMissing.Count(s => s == DataSplit.Test));
    }

    [Fact]
    public void DatasetSplitter_ThrowsOnInvalidRatios()
    {
        var recs = new List<ProcessingRecord> { new() { Id = Guid.NewGuid() } };
        Assert.Throws<ArgumentException>(() => DatasetSplitter.Assign(recs, 0.5, 0.5, 0.5, 42, null));
        Assert.Throws<ArgumentException>(() => DatasetSplitter.Assign(recs, -0.1, 0.6, 0.5, 42, null));
    }

    [Fact]
    public void RecordData_HashIsStableAcrossOrderWhitespaceAndCase()
    {
        var a = new Dictionary<string, string?> { ["Name"] = "  Hello   World ", ["Price"] = "100" };
        var b = new Dictionary<string, string?> { ["price"] = "100", ["name"] = "hello world" };

        Assert.Equal(RecordData.ComputeContentHash(a), RecordData.ComputeContentHash(b));
        Assert.Equal(
            RecordData.ComputeContentHash(a, ["name"]),
            RecordData.ComputeContentHash(b, ["NAME"]));

        var json = RecordData.Serialize(a);
        var roundTrip = RecordData.Deserialize(json);
        Assert.Equal("  Hello   World ", roundTrip["Name"]);
        Assert.Equal("100", roundTrip["Price"]);
        Assert.False(RecordData.IsEmptyRecord(a));
        Assert.True(RecordData.IsEmptyRecord(new Dictionary<string, string?> { ["x"] = "  ", ["y"] = null }));
    }

    [Fact]
    public void ResearchJobStateMachine_EnforcesValidTransitions()
    {
        Assert.True(ResearchJobStateMachine.CanTransition(ResearchJobStatus.Queued, ResearchJobStatus.Running));
        Assert.True(ResearchJobStateMachine.CanTransition(ResearchJobStatus.Running, ResearchJobStatus.Completed));
        Assert.True(ResearchJobStateMachine.CanTransition(ResearchJobStatus.Running, ResearchJobStatus.Failed));
        Assert.True(ResearchJobStateMachine.CanTransition(ResearchJobStatus.Completed, ResearchJobStatus.Queued));
        Assert.False(ResearchJobStateMachine.CanTransition(ResearchJobStatus.Completed, ResearchJobStatus.Running));
        Assert.False(ResearchJobStateMachine.CanTransition(ResearchJobStatus.Stopped, ResearchJobStatus.Paused));
        Assert.Throws<InvalidOperationException>(() =>
            ResearchJobStateMachine.EnsureCanTransition(ResearchJobStatus.Completed, ResearchJobStatus.Running));

        Assert.True(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Completed));
        Assert.True(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Stopped));
        Assert.True(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Failed));
        Assert.False(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Running));

        Assert.True(ResearchJobStateMachine.IsActive(ResearchJobStatus.Queued));
        Assert.True(ResearchJobStateMachine.IsActive(ResearchJobStatus.Running));
        Assert.False(ResearchJobStateMachine.IsActive(ResearchJobStatus.Paused));
    }

    [Fact]
    public void DomainValidators_ValidatesColumnNamesAndSplitRatios()
    {
        Assert.True(DomainValidators.IsValidColumnName("valid_col_1"));
        Assert.False(DomainValidators.IsValidColumnName("1invalid"));
        Assert.False(DomainValidators.IsValidColumnName("bad-name"));
        Assert.False(DomainValidators.IsValidColumnName(""));

        Assert.Empty(DomainValidators.ValidateColumns([], allowEmpty: true));
        Assert.NotEmpty(DomainValidators.ValidateColumns([], allowEmpty: false));
        Assert.NotEmpty(DomainValidators.ValidateColumns([
            new ColumnDefinition { Name = "dup" },
            new ColumnDefinition { Name = "DUP" }
        ]));
        Assert.Empty(DomainValidators.ValidateColumns([
            new ColumnDefinition { Name = "col_a" },
            new ColumnDefinition { Name = "col_b" }
        ]));
        Assert.NotEmpty(DomainValidators.ValidateColumns(
            Enumerable.Range(0, 101).Select(i => new ColumnDefinition { Name = $"c{i}" }).ToList()));

        Assert.True(DomainValidators.AreSplitRatiosValid(0.7, 0.2, 0.1));
        Assert.True(DomainValidators.AreSplitRatiosValid(1.0, 0.0, 0.0));
        Assert.False(DomainValidators.AreSplitRatiosValid(0.5, 0.5, 0.1));
        Assert.False(DomainValidators.AreSplitRatiosValid(-0.2, 0.7, 0.5));
    }
}
