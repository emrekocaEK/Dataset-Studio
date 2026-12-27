using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Services;
using DatasetStudio.Application.Validation;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Tests.Unit.Services;

public sealed class ValidatorsAndHelpersTests
{
    [Fact]
    public void CreateProjectValidator_AcceptsValidRequest()
    {
        var validator = new CreateProjectRequestValidator();
        var req = new CreateProjectRequest(
            "EV Cars",
            "Electric vehicles dataset",
            "electric cars 2026",
            [
                new ColumnDefinition { Name = "model", DisplayName = "Model", DataType = ColumnDataType.Text, Required = true },
                new ColumnDefinition { Name = "range_km", DisplayName = "Range (km)", DataType = ColumnDataType.Integer }
            ]);

        var result = validator.Validate(req);
        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1startsWithDigit")]
    [InlineData("has space")]
    [InlineData("has-dash")]
    public void ColumnDefinitionValidator_RejectsInvalidNames(string name)
    {
        var validator = new ColumnDefinitionValidator();
        var result = validator.Validate(new ColumnDefinition { Name = name });
        Assert.False(result.IsValid);
    }

    [Fact]
    public void CreateProjectValidator_RejectsDuplicateColumnNames_CaseInsensitive()
    {
        var validator = new CreateProjectRequestValidator();
        var req = new CreateProjectRequest(
            "Dup Cols",
            null,
            null,
            [
                new ColumnDefinition { Name = "price" },
                new ColumnDefinition { Name = "PRICE" }
            ]);

        var result = validator.Validate(req);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("Duplicate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CreateProjectValidator_AllowsEmptyColumnsForAutoSchema_AndRejectsInvalidColumnName()
    {
        var validator = new CreateProjectRequestValidator();
        var autoReq = new CreateProjectRequest("Auto Schema Project", null, null, []);
        var autoResult = validator.Validate(autoReq);
        Assert.True(autoResult.IsValid);

        var badColReq = new CreateProjectRequest("Bad Col Project", null, null, [new ColumnDefinition { Name = "1bad-col" }]);
        var badColResult = validator.Validate(badColReq);
        Assert.False(badColResult.IsValid);
    }

    [Fact]
    public void CreateResearchJobValidator_RequiresUrlOrAutoDiscoverWithTopic()
    {
        var validator = new CreateResearchJobRequestValidator();

        var invalid = new CreateResearchJobRequest(
            Guid.NewGuid(),
            "Empty job",
            null,
            new ResearchOptions { Urls = [], AutoDiscover = false });
        Assert.False(validator.Validate(invalid).IsValid);

        var validByUrl = new CreateResearchJobRequest(
            Guid.NewGuid(),
            "URL job",
            null,
            new ResearchOptions { Urls = ["https://example.com"], AutoDiscover = false });
        Assert.True(validator.Validate(validByUrl).IsValid);

        var validByTopic = new CreateResearchJobRequest(
            Guid.NewGuid(),
            "Topic job",
            "climate data",
            new ResearchOptions { Urls = [], AutoDiscover = true });
        Assert.True(validator.Validate(validByTopic).IsValid);
    }

    [Fact]
    public void CreateResearchJobValidator_RejectsOutOfRangeOptions()
    {
        var validator = new CreateResearchJobRequestValidator();
        var req = new CreateResearchJobRequest(
            Guid.NewGuid(),
            "Bad options",
            "topic",
            new ResearchOptions
            {
                AutoDiscover = true,
                MaxSources = 0,
                MaxDepth = 99,
                Parallelism = 50,
                RequestDelayMs = -1
            });

        var result = validator.Validate(req);
        Assert.False(result.IsValid);
        Assert.True(result.Errors.Count >= 4);
    }

    [Theory]
    [InlineData(0.8, 0.1, 0.1, true)]
    [InlineData(0.7, 0.2, 0.1, true)]
    [InlineData(1.0, 0.0, 0.0, true)]
    [InlineData(0.5, 0.5, 0.5, false)]
    [InlineData(-0.1, 0.6, 0.5, false)]
    [InlineData(0.5, 0.2, 0.2, false)]
    public void SplitRequestValidator_ValidatesRatioSum(double train, double val, double test, bool expected)
    {
        var validator = new SplitRequestValidator();
        var req = new SplitRequest(Guid.NewGuid(), train, val, test);
        Assert.Equal(expected, validator.Validate(req).IsValid);
    }

    [Fact]
    public void CleaningPipelineValidator_ValidatesStepKindsAndOperations()
    {
        var validator = new CleaningPipelineValidator();

        var valid = new List<CleaningStep>
        {
            new() { Kind = "transform", Column = "title", Operation = "trim" },
            new() { Kind = "filter", Column = "price", Operation = "gt", Value = "10" },
            new() { Kind = "dedupe", KeyColumns = ["title"], Fuzzy = false }
        };
        Assert.True(validator.Validate(valid).IsValid);

        var invalidKind = new List<CleaningStep> { new() { Kind = "unknown", Operation = "trim" } };
        Assert.False(validator.Validate(invalidKind).IsValid);

        var missingOp = new List<CleaningStep> { new() { Kind = "transform", Column = "title", Operation = "" } };
        Assert.False(validator.Validate(missingOp).IsValid);

        var badCol = new List<CleaningStep> { new() { Kind = "filter", Column = "bad col!", Operation = "equals", Value = "x" } };
        Assert.False(validator.Validate(badCol).IsValid);
    }

    [Theory]
    [InlineData(ResearchJobStatus.Queued, ResearchJobStatus.Running, true)]
    [InlineData(ResearchJobStatus.Queued, ResearchJobStatus.Paused, true)]
    [InlineData(ResearchJobStatus.Queued, ResearchJobStatus.Stopped, true)]
    [InlineData(ResearchJobStatus.Queued, ResearchJobStatus.Completed, false)]
    [InlineData(ResearchJobStatus.Running, ResearchJobStatus.Completed, true)]
    [InlineData(ResearchJobStatus.Running, ResearchJobStatus.Failed, true)]
    [InlineData(ResearchJobStatus.Running, ResearchJobStatus.Paused, true)]
    [InlineData(ResearchJobStatus.Paused, ResearchJobStatus.Queued, true)]
    [InlineData(ResearchJobStatus.Paused, ResearchJobStatus.Completed, false)]
    [InlineData(ResearchJobStatus.Stopped, ResearchJobStatus.Queued, true)]
    [InlineData(ResearchJobStatus.Failed, ResearchJobStatus.Queued, true)]
    [InlineData(ResearchJobStatus.Completed, ResearchJobStatus.Running, false)]
    public void ResearchJobStateMachine_EnforcesExpectedTransitions(
        ResearchJobStatus from,
        ResearchJobStatus to,
        bool expected)
    {
        Assert.Equal(expected, ResearchJobStateMachine.CanTransition(from, to));
    }

    [Fact]
    public void ResearchJobStateMachine_IdentifiesTerminalAndActiveStates()
    {
        Assert.True(ResearchJobStateMachine.IsActive(ResearchJobStatus.Queued));
        Assert.True(ResearchJobStateMachine.IsActive(ResearchJobStatus.Running));
        Assert.False(ResearchJobStateMachine.IsActive(ResearchJobStatus.Paused));

        Assert.True(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Completed));
        Assert.True(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Stopped));
        Assert.True(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Failed));
        Assert.False(ResearchJobStateMachine.IsTerminal(ResearchJobStatus.Running));
    }

    [Fact]
    public void JobProgressPercent_CalculatesSafely()
    {
        var completed = new ResearchJob { Status = ResearchJobStatus.Completed, DiscoveredCount = 10, ProcessedCount = 10 };
        Assert.Equal(100.0, ServiceHelpers.ComputeProgressPercent(completed));

        var half = new ResearchJob { Status = ResearchJobStatus.Running, DiscoveredCount = 10, ProcessedCount = 5 };
        Assert.Equal(50.0, ServiceHelpers.ComputeProgressPercent(half));

        var queuedEmpty = new ResearchJob { Status = ResearchJobStatus.Queued, DiscoveredCount = 0, ProcessedCount = 0 };
        Assert.Equal(0.0, ServiceHelpers.ComputeProgressPercent(queuedEmpty));

        var capped = new ResearchJob { Status = ResearchJobStatus.Running, DiscoveredCount = 10, ProcessedCount = 12 };
        Assert.Equal(99.0, ServiceHelpers.ComputeProgressPercent(capped));
    }

    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line1\nline2", "\"line1\nline2\"")]
    [InlineData(null, "")]
    public void CsvEscape_FormatsValuesProperly(string? input, string expected)
    {
        Assert.Equal(expected, ServiceHelpers.CsvEscape(input));
    }

    [Fact]
    public void SanitizeFileName_RemovesPathTraversalAndInvalidChars()
    {
        var clean = ServiceHelpers.SanitizeFileName("../../evil<name>?.csv");
        Assert.DoesNotContain("/", clean);
        Assert.DoesNotContain("\\", clean);
        Assert.DoesNotContain("<", clean);
        Assert.DoesNotContain(">", clean);
        Assert.DoesNotContain("?", clean);
        Assert.EndsWith(".csv", clean);
    }
}
