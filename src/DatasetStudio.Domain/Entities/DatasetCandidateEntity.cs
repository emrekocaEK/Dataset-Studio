using System.Text.Json;
using System.Text.Json.Serialization;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Domain.Entities;

public sealed record DatasetCandidateFile(
    string Path,
    string DownloadUrl,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DocumentKind Format,
    string? Split = null,
    long? SizeBytes = null,
    string? Checksum = null,
    long? EstimatedRows = null);

public class DatasetCandidate : BaseEntity
{
    public Guid OwnerId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? LastJobId { get; set; }
    public string SearchTopic { get; set; } = string.Empty;
    public string RequestedColumnsJson { get; set; } = "[]";
    public string CanonicalKey { get; set; } = string.Empty;
    public DiscoveryMethod Platform { get; set; } = DiscoveryMethod.HuggingFace;
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string DatasetPageUrl { get; set; } = string.Empty;
    public string? PrimaryDownloadUrl { get; set; }
    public string? Description { get; set; }
    public DatasetRelevance Relevance { get; set; } = DatasetRelevance.PartialMatch;
    public double RelevanceScore { get; set; }
    public string? RelevanceReason { get; set; }
    public DatasetModality Modality { get; set; } = DatasetModality.Unknown;
    public DocumentKind PrimaryFormat { get; set; } = DocumentKind.Unknown;
    public long? TotalSizeBytes { get; set; }
    public long? EstimatedRowCount { get; set; }
    public int ColumnCount { get; set; }
    public string ColumnsJson { get; set; } = "[]";
    public string FilesJson { get; set; } = "[]";
    public string TagsJson { get; set; } = "[]";
    public string SampleRowsJson { get; set; } = "[]";
    public string? License { get; set; }
    public bool RequiresAuth { get; set; }
    public CandidateReviewStatus ReviewStatus { get; set; } = CandidateReviewStatus.Discovered;
    public SourceProcessingStage ProcessingStage { get; set; } = SourceProcessingStage.Discovered;
    public int ImportedRecordCount { get; set; }
    public int? VerifiedRowCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<ColumnDefinition> GetColumns()
        => DeserializeList<ColumnDefinition>(ColumnsJson);

    public void SetColumns(IReadOnlyList<ColumnDefinition> columns)
    {
        ColumnsJson = JsonSerializer.Serialize(columns, ResearchOptions.JsonOptions);
        ColumnCount = columns.Count;
    }

    public List<DatasetCandidateFile> GetFiles()
        => DeserializeList<DatasetCandidateFile>(FilesJson);

    public void SetFiles(IReadOnlyList<DatasetCandidateFile> files)
        => FilesJson = JsonSerializer.Serialize(files, ResearchOptions.JsonOptions);

    public List<string> GetTags()
        => DeserializeList<string>(TagsJson);

    public void SetTags(IReadOnlyList<string> tags)
        => TagsJson = JsonSerializer.Serialize(tags, ResearchOptions.JsonOptions);

    public List<string> GetRequestedColumns()
        => DeserializeList<string>(RequestedColumnsJson);

    public void SetRequestedColumns(IReadOnlyList<string> cols)
        => RequestedColumnsJson = JsonSerializer.Serialize(cols, ResearchOptions.JsonOptions);

    public List<Dictionary<string, string?>> GetSampleRows()
        => DeserializeList<Dictionary<string, string?>>(SampleRowsJson);

    public void SetSampleRows(IReadOnlyList<Dictionary<string, string?>> rows)
        => SampleRowsJson = JsonSerializer.Serialize(rows, ResearchOptions.JsonOptions);

    private static List<T> DeserializeList<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, ResearchOptions.JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
