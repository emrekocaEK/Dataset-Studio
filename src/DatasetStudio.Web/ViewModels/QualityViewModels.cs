using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Web.ViewModels;

public sealed class QualityIndexViewModel
{
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public Guid? SelectedProjectId { get; set; }
    public string? SelectedProjectName { get; set; }
    public string? SelectedProjectTopic { get; set; }
    public int RecordCount { get; set; }
    public IReadOnlyList<CollectedDatasetSummaryDto> CollectedDatasets { get; set; } = [];
    public IReadOnlyList<QualityReportDto> Reports { get; set; } = [];
    public QualityReportDto? LatestReport { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class QualityReportViewModel
{
    public QualityReportDto? Report { get; set; }
    public Guid ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public bool ShowBackLink { get; set; } = true;
    public string? ErrorMessage { get; set; }
}
