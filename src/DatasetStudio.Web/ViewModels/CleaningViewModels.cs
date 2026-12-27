using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Web.ViewModels;

public sealed class CleaningIndexViewModel
{
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public Guid? SelectedProjectId { get; set; }
    public string? SelectedProjectName { get; set; }
    public int RecordCount { get; set; }
    public IReadOnlyList<ColumnDefinition> Columns { get; set; } = [];
    public IReadOnlyList<FilterRun> Runs { get; set; } = [];
    public string? ErrorMessage { get; set; }
}

public sealed class CleaningPipelineRequest
{
    public Guid ProjectId { get; set; }
    public List<CleaningStep> Steps { get; set; } = [];
    public bool CreateVersionFirst { get; set; } = true;
}
