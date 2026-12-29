using DatasetStudio.Application.Dtos;

namespace DatasetStudio.Web.ViewModels;

public sealed class DatasetsIndexViewModel
{
    public IReadOnlyList<DatasetListItemDto> Datasets { get; init; } = [];
    public IReadOnlyList<CollectedDatasetSummaryDto> CollectedDatasets { get; init; } = [];
    public IReadOnlyList<ProjectSummaryDto> Projects { get; init; } = [];
    public Guid? FilterProjectId { get; init; }
    public string? ErrorMessage { get; init; }

    public int TotalDatasets => CollectedDatasets.Count > 0 ? CollectedDatasets.Count : Datasets.Count;
    public int TotalRecords => CollectedDatasets.Count > 0 ? CollectedDatasets.Sum(d => d.Source.RecordCount) : Datasets.Sum(d => d.RecordCount);
    public int TotalRawRecords => Datasets.Sum(d => d.RawRecordCount);
    public int TotalDuplicates => CollectedDatasets.Count > 0 ? CollectedDatasets.Sum(d => d.Suitability.DuplicateCount) : Datasets.Sum(d => d.DuplicateCount);
    public int MlRecommendedCount => CollectedDatasets.Count(d => d.Suitability.PrimaryParadigm == "MachineLearning");
    public int DlOrHybridCount => CollectedDatasets.Count(d => d.Suitability.PrimaryParadigm != "MachineLearning");
}

public sealed class DatasetDetailsViewModel
{
    public ProjectDetailDto? Project { get; init; }
    public IReadOnlyList<CollectedDatasetSummaryDto> CollectedDatasets { get; init; } = [];
    public CollectedDatasetSummaryDto? SelectedDataset { get; init; }
    public Guid? SelectedSourceId { get; init; }
    public IReadOnlyList<ExportDto> Exports { get; init; } = [];
    public IReadOnlyList<VersionDto> Versions { get; init; } = [];
    public IReadOnlyList<SourceItemDto> Sources { get; init; } = [];
    public int SourcesCount { get; init; }
    public string ActiveTab { get; init; } = "grid";
    public bool OpenExportModal { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class UpdateCellRequest
{
    public Guid RecordId { get; set; }
    public string Column { get; set; } = string.Empty;
    public string? Value { get; set; }
}

public sealed class AddRowRequest
{
    public Dictionary<string, string?> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class BulkDeleteRequest
{
    public List<Guid> RecordIds { get; set; } = [];
}

public sealed class ExportFormRequest
{
    public string? Format { get; set; }
    public string? SplitMode { get; set; }
    public Guid? VersionId { get; set; }
    public bool IncludeMetadataColumns { get; set; }
}

public sealed class CreateVersionRequest
{
    public string? Note { get; set; }
}

public sealed class DeleteColumnRequest
{
    public string Column { get; set; } = string.Empty;
}
