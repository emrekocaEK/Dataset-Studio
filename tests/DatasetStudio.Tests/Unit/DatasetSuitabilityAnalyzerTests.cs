using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Tests.Unit;

public sealed class DatasetSuitabilityAnalyzerTests
{
    [Fact]
    public void SmallTabularDataset_RecommendsClassicalMl_AndFlagsDlLimitation()
    {
        var source = new Source
        {
            Id = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            Url = "https://archive.ics.uci.edu/dataset/17/breast+cancer.csv",
            Domain = "archive.ics.uci.edu",
            DiscoveryMethod = DiscoveryMethod.Uci,
            DocumentKind = DocumentKind.Csv,
            Title = "Breast Cancer Wisconsin",
            License = "CC-BY-4.0",
            RecordCount = 569
        };

        var columns = new List<ColumnDefinition>
        {
            new() { Name = "id", DisplayName = "ID", DataType = ColumnDataType.Integer },
            new() { Name = "radius_mean", DisplayName = "Radius Mean", DataType = ColumnDataType.Decimal },
            new() { Name = "texture_mean", DisplayName = "Texture Mean", DataType = ColumnDataType.Decimal },
            new() { Name = "perimeter_mean", DisplayName = "Perimeter Mean", DataType = ColumnDataType.Decimal },
            new() { Name = "diagnosis", DisplayName = "Diagnosis", DataType = ColumnDataType.Category }
        };

        var rows = Enumerable.Range(0, 569).Select(i => new Dictionary<string, string?>
        {
            ["id"] = (10000 + i).ToString(),
            ["radius_mean"] = (10.5 + (i % 15) * 0.7).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            ["texture_mean"] = (14.0 + (i % 10) * 1.1).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            ["perimeter_mean"] = (70.0 + (i % 20) * 3.2).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            ["diagnosis"] = i % 3 == 0 ? "M" : "B"
        }).ToList();

        var result = DatasetSuitabilityAnalyzer.Analyze(source, "meme kanseri", columns, rows, 569);

        Assert.Equal("MachineLearning", result.PrimaryParadigm);
        Assert.Contains(result.RecommendedModels, m => m.Contains("XGBoost", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Pros, p => p.Contains("CC-BY-4.0", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Pros, p => p.Contains("diagnosis", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Cons, c => c.Contains("Derin", StringComparison.OrdinalIgnoreCase) || c.Contains("ML", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("id", result.DropCandidateColumns);
        Assert.Equal("diagnosis", result.InferredTargetColumn);
        Assert.True(result.CompletenessPercent >= 99.9);
        Assert.True(result.SuitabilityScore > 60);
    }

    [Fact]
    public void LargeTabularDataset_RecommendsHybridMlAndDl()
    {
        var source = new Source
        {
            Id = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            Url = "https://huggingface.co/datasets/scikit-learn/adult-census-income",
            Domain = "huggingface.co",
            DiscoveryMethod = DiscoveryMethod.HuggingFace,
            DocumentKind = DocumentKind.Parquet,
            Title = "Adult Census Income",
            License = "CC0-1.0",
            RecordCount = 32561
        };

        var columns = new List<ColumnDefinition>
        {
            new() { Name = "age", DataType = ColumnDataType.Integer },
            new() { Name = "workclass", DataType = ColumnDataType.Category },
            new() { Name = "education", DataType = ColumnDataType.Category },
            new() { Name = "hours_per_week", DataType = ColumnDataType.Integer },
            new() { Name = "income", DataType = ColumnDataType.Category }
        };

        var rows = Enumerable.Range(0, 400).Select(i => new Dictionary<string, string?>
        {
            ["age"] = (20 + (i % 45)).ToString(),
            ["workclass"] = (i % 3) switch { 0 => "Private", 1 => "Self-emp", _ => "Gov" },
            ["education"] = (i % 4) switch { 0 => "Bachelors", 1 => "HS-grad", 2 => "Masters", _ => "PhD" },
            ["hours_per_week"] = (30 + (i % 25)).ToString(),
            ["income"] = i % 4 == 0 ? ">50K" : "<=50K"
        }).ToList();

        var result = DatasetSuitabilityAnalyzer.Analyze(source, "gelir tahmini", columns, rows, 32561);

        Assert.Equal("HybridMlAndDl", result.PrimaryParadigm);
        Assert.Contains(result.RecommendedModels, m => m.Contains("LightGBM", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.RecommendedModels, m => m.Contains("FT-Transformer", StringComparison.OrdinalIgnoreCase) || m.Contains("TabNet", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Geniş (10B–100B)", result.ScaleTier);
        Assert.True(result.SuitabilityScore >= 80);
    }

    [Fact]
    public void LongTextCorpus_RecommendsDeepLearningNlp()
    {
        var source = new Source
        {
            Id = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            Url = "https://huggingface.co/datasets/imdb/train.parquet",
            Domain = "huggingface.co",
            DiscoveryMethod = DiscoveryMethod.HuggingFace,
            DocumentKind = DocumentKind.Parquet,
            Title = "Movie Reviews Sentiment",
            RecordCount = 2500
        };

        var columns = new List<ColumnDefinition>
        {
            new() { Name = "review_text", DataType = ColumnDataType.Text },
            new() { Name = "sentiment", DataType = ColumnDataType.Category }
        };

        var rows = Enumerable.Range(0, 200).Select(i => new Dictionary<string, string?>
        {
            ["review_text"] = $"This film #{i} delivered remarkable cinematography, nuanced pacing, and compelling character development throughout every single scene in the story.",
            ["sentiment"] = i % 2 == 0 ? "positive" : "negative"
        }).ToList();

        var result = DatasetSuitabilityAnalyzer.Analyze(source, "duygu analizi", columns, rows, 2500);

        Assert.Equal("DeepLearning", result.PrimaryParadigm);
        Assert.Contains(result.RecommendedModels, m => m.Contains("BERT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.ApplicableTasks, t => t.Contains("Metin", StringComparison.OrdinalIgnoreCase));
    }
}
