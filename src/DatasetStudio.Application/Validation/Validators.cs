using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;
using FluentValidation;

namespace DatasetStudio.Application.Validation;

public sealed class ColumnDefinitionValidator : AbstractValidator<ColumnDefinition>
{
    public ColumnDefinitionValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("Column name is required.")
            .Must(DomainValidators.IsValidColumnName)
            .WithMessage("Column name must match ^[A-Za-z_][A-Za-z0-9_]{0,63}$.");

        RuleFor(x => x.DisplayName)
            .MaximumLength(120).WithMessage("Display name must be at most 120 characters.");

        RuleFor(x => x.Description)
            .MaximumLength(500).WithMessage("Description must be at most 500 characters.");

        RuleFor(x => x.Selector)
            .MaximumLength(500).WithMessage("Selector must be at most 500 characters.");
    }
}

public sealed class ColumnsCollectionValidator : AbstractValidator<IReadOnlyList<ColumnDefinition>>
{
    public ColumnsCollectionValidator()
    {
        RuleFor(x => x)
            .NotNull()
            .Must(cols => cols is not null && cols.Count > 0)
            .WithMessage("At least one column is required.")
            .Must(cols => cols is null || cols.Count <= 100)
            .WithMessage("At most 100 columns are allowed.")
            .Custom((cols, ctx) =>
            {
                if (cols is null) return;
                foreach (var error in DomainValidators.ValidateColumns(cols))
                {
                    ctx.AddFailure(error);
                }
            });
    }
}

public sealed class CreateProjectRequestValidator : AbstractValidator<CreateProjectRequest>
{
    public CreateProjectRequestValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("Project name is required.")
            .MaximumLength(200).WithMessage("Project name must be at most 200 characters.");

        RuleFor(x => x.Description)
            .MaximumLength(2000).WithMessage("Description must be at most 2000 characters.");

        RuleFor(x => x.Topic)
            .MaximumLength(500).WithMessage("Topic must be at most 500 characters.");

        RuleFor(x => x.Columns)
            .NotNull().WithMessage("Columns are required.")
            .Custom((cols, ctx) =>
            {
                foreach (var error in DomainValidators.ValidateColumns(cols))
                {
                    ctx.AddFailure("Columns", error);
                }
            });
    }
}

public sealed class UpdateProjectRequestValidator : AbstractValidator<UpdateProjectRequest>
{
    public UpdateProjectRequestValidator()
    {
        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("Project name is required.")
            .MaximumLength(200).WithMessage("Project name must be at most 200 characters.");

        RuleFor(x => x.Description)
            .MaximumLength(2000).WithMessage("Description must be at most 2000 characters.");

        RuleFor(x => x.Topic)
            .MaximumLength(500).WithMessage("Topic must be at most 500 characters.");
    }
}

public sealed class ResearchOptionsValidator : AbstractValidator<ResearchOptions>
{
    public ResearchOptionsValidator()
    {
        RuleFor(x => x.MaxSources)
            .InclusiveBetween(1, 5000).WithMessage("Max sources must be between 1 and 5000.");

        RuleFor(x => x.MaxDepth)
            .InclusiveBetween(0, 5).WithMessage("Max depth must be between 0 and 5.");

        RuleFor(x => x.MaxPagesPerDomain)
            .InclusiveBetween(1, 1000).WithMessage("Max pages per domain must be between 1 and 1000.");

        RuleFor(x => x.DurationMinutes)
            .InclusiveBetween(1, 1440).When(x => x.DurationMinutes.HasValue)
            .WithMessage("Duration must be between 1 and 1440 minutes.");

        RuleFor(x => x.Parallelism)
            .InclusiveBetween(1, 16).WithMessage("Parallelism must be between 1 and 16.");

        RuleFor(x => x.RequestDelayMs)
            .InclusiveBetween(0, 60000).WithMessage("Request delay must be between 0 and 60000 ms.");

        RuleFor(x => x.MaxRetries)
            .InclusiveBetween(0, 10).WithMessage("Max retries must be between 0 and 10.");

        RuleFor(x => x.MinTextLength)
            .GreaterThanOrEqualTo(0).WithMessage("Minimum text length cannot be negative.");
    }
}

public sealed class CreateResearchJobRequestValidator : AbstractValidator<CreateResearchJobRequest>
{
    public CreateResearchJobRequestValidator()
    {
        RuleFor(x => x.ProjectId)
            .NotEmpty().WithMessage("Project ID is required.");

        RuleFor(x => x.Name)
            .NotEmpty().WithMessage("Job name is required.")
            .MaximumLength(250).WithMessage("Job name must be at most 250 characters.");

        RuleFor(x => x.Topic)
            .MaximumLength(1000).WithMessage("Topic must be at most 1000 characters.");

        RuleFor(x => x.Options)
            .NotNull().WithMessage("Research options are required.")
            .SetValidator(new ResearchOptionsValidator());

        RuleFor(x => x.NewColumns)
            .Custom((cols, ctx) =>
            {
                if (cols is null || cols.Count == 0) return;
                foreach (var error in DomainValidators.ValidateColumns(cols))
                {
                    ctx.AddFailure("NewColumns", error);
                }
            });

        RuleFor(x => x)
            .Must(r => r.Options is not null &&
                       ((r.Options.Urls is { Count: > 0 } && r.Options.Urls.Any(u => !string.IsNullOrWhiteSpace(u))) ||
                        (r.Options.AutoDiscover && !string.IsNullOrWhiteSpace(r.Topic))))
            .WithMessage("Provide at least one URL or enable auto-discovery with a topic.");
    }
}

public sealed class SplitRequestValidator : AbstractValidator<SplitRequest>
{
    public SplitRequestValidator()
    {
        RuleFor(x => x.ProjectId)
            .NotEmpty().WithMessage("Project ID is required.");

        RuleFor(x => x)
            .Must(x => DomainValidators.AreSplitRatiosValid(x.TrainRatio, x.ValidationRatio, x.TestRatio))
            .WithMessage("Split ratios must be non-negative and sum to 1.0.");

        RuleFor(x => x.StratifyColumn)
            .Must(c => string.IsNullOrWhiteSpace(c) || DomainValidators.IsValidColumnName(c))
            .WithMessage("Invalid stratify column name.");
    }
}

public sealed class CleaningStepValidator : AbstractValidator<CleaningStep>
{
    private static readonly HashSet<string> ValidKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "filter", "transform", "dedupe"
    };

    public CleaningStepValidator()
    {
        RuleFor(x => x.Kind)
            .NotEmpty().WithMessage("Step kind is required.")
            .Must(k => ValidKinds.Contains(k))
            .WithMessage("Step kind must be 'filter', 'transform', or 'dedupe'.");

        RuleFor(x => x.Operation)
            .NotEmpty().WithMessage("Step operation is required.")
            .When(x => !string.Equals(x.Kind, "dedupe", StringComparison.OrdinalIgnoreCase));

        RuleFor(x => x.Column)
            .Must(c => string.IsNullOrWhiteSpace(c) || DomainValidators.IsValidColumnName(c))
            .WithMessage("Invalid column name in cleaning step.");
    }
}

public sealed class CleaningPipelineValidator : AbstractValidator<IReadOnlyList<CleaningStep>>
{
    public CleaningPipelineValidator()
    {
        RuleFor(x => x)
            .NotNull()
            .Must(steps => steps is not null && steps.Count <= 50)
            .WithMessage("At most 50 cleaning steps are allowed.");

        RuleForEach(x => x)
            .SetValidator(new CleaningStepValidator());
    }
}
