using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Dtos;

// Projects & Schemas
public sealed record ProjectSummaryDto(
    Guid Id,
    string Name,
    string? Description,
    string? Topic,
    Guid OwnerId,
    bool IsArchived,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int RecordCount,
    int JobCount,
    int VersionCount,
    int ColumnCount);

public sealed record ProjectDetailDto(
    Guid Id,
    string Name,
    string? Description,
    string? Topic,
    Guid OwnerId,
    bool IsArchived,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? CurrentSchemaId,
    int CurrentSchemaVersion,
    IReadOnlyList<ColumnDefinition> Columns,
    int RecordCount,
    int RawRecordCount,
    int SourceCount,
    int JobCount,
    int VersionCount,
    int ExportCount);

public sealed record CreateProjectRequest(
    string Name,
    string? Description,
    string? Topic,
    List<ColumnDefinition> Columns);

public sealed record UpdateProjectRequest(
    string Name,
    string? Description,
    string? Topic,
    bool IsArchived = false);

// Research Jobs & SignalR
public sealed record CreateResearchJobRequest(
    Guid ProjectId,
    string Name,
    string? Topic,
    ResearchOptions Options,
    List<ColumnDefinition>? NewColumns = null);

public sealed record ResearchJobSummaryDto(
    Guid Id,
    Guid ProjectId,
    string ProjectName,
    string Name,
    string? Topic,
    JobKind Kind,
    ResearchJobStatus Status,
    RequestedAction RequestedAction,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    long ElapsedSeconds,
    int? DurationMinutes,
    int DiscoveredCount,
    int ProcessedCount,
    int SucceededCount,
    int FailedCount,
    int RecordCount,
    string? StopReason,
    string? LastError,
    double ProgressPercent);

public sealed record JobProgressDto(
    Guid JobId,
    Guid ProjectId,
    ResearchJobStatus Status,
    RequestedAction RequestedAction,
    long ElapsedSeconds,
    int? DurationMinutes,
    int DiscoveredCount,
    int ProcessedCount,
    int SucceededCount,
    int FailedCount,
    int RecordCount,
    double ProgressPercent,
    DateTimeOffset Timestamp);

public sealed record JobEventDto(
    Guid Id,
    Guid JobId,
    DateTimeOffset Timestamp,
    EventLevel Level,
    string Message,
    string? Url);

public sealed record JobStatusDto(
    Guid JobId,
    Guid ProjectId,
    ResearchJobStatus Status,
    string? StopReason,
    string? LastError,
    DateTimeOffset Timestamp);

public sealed record SourceItemDto(
    Guid Id,
    Guid JobId,
    string Url,
    string Domain,
    DiscoveryMethod DiscoveryMethod,
    int Depth,
    SourceStatus Status,
    int Attempts,
    DocumentKind DocumentKind,
    string? Title,
    string? LastError,
    int RecordCount,
    Guid? LatestFetchId,
    int? LatestHttpStatus,
    long? LatestByteSize,
    SourceProcessingStage ProcessingStage = SourceProcessingStage.Discovered,
    CollectionMode CollectionMode = CollectionMode.WebCollection,
    DatasetDownloadMode DownloadMode = DatasetDownloadMode.FullDataset,
    string? SplitHint = null,
    long? ExpectedRowCount = null,
    int? VerifiedRowCount = null,
    int MalformedRowCount = 0,
    string? License = null,
    string? OriginalFileName = null,
    bool ReusedCachedFile = false,
    string? Sha256 = null);

// Smart Dataset Discovery & Review
public sealed record DatasetCandidateDto(
    Guid Id,
    string CanonicalKey,
    DiscoveryMethod Platform,
    string ExternalId,
    string Title,
    string DatasetPageUrl,
    string? PrimaryDownloadUrl,
    string? Description,
    DatasetRelevance Relevance,
    double RelevanceScore,
    string? RelevanceReason,
    DatasetModality Modality,
    DocumentKind PrimaryFormat,
    long? TotalSizeBytes,
    long? EstimatedRowCount,
    int ColumnCount,
    IReadOnlyList<ColumnDefinition> Columns,
    IReadOnlyList<DatasetCandidateFile> Files,
    IReadOnlyList<string> Tags,
    IReadOnlyList<Dictionary<string, string?>> SampleRows,
    string? License,
    bool RequiresAuth,
    CandidateReviewStatus ReviewStatus,
    SourceProcessingStage ProcessingStage,
    int ImportedRecordCount,
    int? VerifiedRowCount,
    Guid? ProjectId,
    Guid? LastJobId,
    string? LastError);

public sealed record DatasetPreviewDto(
    Guid CandidateId,
    string Title,
    bool IsPreviewOnly,
    int PreviewRowCount,
    long? TotalEstimatedRows,
    IReadOnlyList<ColumnDefinition> Columns,
    IReadOnlyList<Dictionary<string, string?>> Rows,
    IReadOnlyList<DatasetCandidateFile> Files,
    string? ReadmeExcerpt,
    bool RequiresAuth = false,
    ProviderKind? MissingProvider = null,
    string? Message = null);

public sealed record StartCandidateDownloadRequest(
    Guid CandidateId,
    Guid? ProjectId,
    bool CreateNewProject,
    string? NewProjectName,
    DatasetDownloadMode DownloadMode = DatasetDownloadMode.FullDataset,
    List<string>? SelectedFileUrls = null,
    bool ConfirmLargeDownload = false,
    List<ColumnDefinition>? TargetColumns = null,
    bool AllowDuplicate = false);

public sealed record StartCandidateDownloadResult(
    bool Started,
    bool RequiresLargeFileConfirmation,
    bool RequiresProviderAuth,
    ProviderKind? MissingProvider,
    long TotalBytes,
    int FileCount,
    Guid? JobId,
    Guid? ProjectId,
    string? RedirectUrl,
    string? Message,
    bool AlreadyAdded = false);

// Dataset Grid
public sealed record DatasetListItemDto(
    Guid ProjectId,
    string ProjectName,
    string? Topic,
    int RecordCount,
    int RawRecordCount,
    int VersionCount,
    int DuplicateCount,
    DateTimeOffset UpdatedAt);

public sealed record DatasetRecordRowDto(
    Guid Id,
    Guid? RawRecordId,
    Dictionary<string, string?> Values,
    bool IsDuplicate,
    Guid? DuplicateOfId,
    DataSplit Split,
    string? SourceUrl,
    DateTimeOffset UpdatedAt);

public sealed record DatasetGridResponseDto(
    IReadOnlyList<ColumnDefinition> Columns,
    IReadOnlyList<DatasetRecordRowDto> Rows,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages);

public sealed record RecordCompareDto(
    Guid RecordId,
    Guid? RawRecordId,
    string? SourceUrl,
    string? ExtractorKind,
    IReadOnlyList<ColumnDiffDto> Diffs);

public sealed record ColumnDiffDto(
    string Column,
    string? RawValue,
    string? ProcessedValue,
    bool Changed);

// Cleaning, Dedupe, Split
public sealed class CleaningStep
{
    public string Kind { get; set; } = string.Empty; // "filter" | "transform" | "dedupe"
    public string? Column { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string? Value { get; set; }
    public string? Value2 { get; set; }
    public string? Mode { get; set; } // keep | remove, constant | mean | median | mode
    public List<string> KeyColumns { get; set; } = [];
    public bool Fuzzy { get; set; }
}

public sealed record CleaningPreviewRowDto(
    Guid RecordId,
    string Action, // "keep" | "remove" | "modify" | "duplicate"
    Dictionary<string, string?> Before,
    Dictionary<string, string?> After,
    IReadOnlyList<string> ChangedColumns);

public sealed record CleaningResultDto(
    int InputCount,
    int OutputCount,
    int RemovedCount,
    int ModifiedCount,
    int DuplicateCount,
    Guid? VersionBeforeId,
    IReadOnlyList<CleaningPreviewRowDto> PreviewRows);

public sealed record SplitRequest(
    Guid ProjectId,
    double TrainRatio,
    double ValidationRatio,
    double TestRatio,
    int Seed = 42,
    string? StratifyColumn = null);

public sealed record SplitResultDto(
    int TotalCount,
    int TrainCount,
    int ValidationCount,
    int TestCount);

// Quality Analysis
public sealed class ColumnQualityDto
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public ColumnDataType DataType { get; set; }
    public int TotalCount { get; set; }
    public int MissingCount { get; set; }
    public double MissingPercent { get; set; }
    public double CompletenessPercent { get; set; }
    public int DistinctCount { get; set; }
    public double TypeValidityPercent { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? Mean { get; set; }
    public double? Median { get; set; }
    public int OutlierCount { get; set; }
    public int? MinLength { get; set; }
    public int? MaxLength { get; set; }
    public double? AvgLength { get; set; }
    public List<TopValueDto> TopValues { get; set; } = [];
}

public sealed record TopValueDto(string Value, int Count);

public sealed class QualityReportDto
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int RecordCount { get; set; }
    public int DuplicateCount { get; set; }
    public double DuplicatePercent { get; set; }
    public double CompletenessScore { get; set; }
    public double ValidityScore { get; set; }
    public double UniquenessScore { get; set; }
    public double OutlierPenalty { get; set; }
    public double OverallScore { get; set; }
    public List<ColumnQualityDto> Columns { get; set; } = [];
    public List<List<bool>> MissingMatrix { get; set; } = []; // rows x columns (true = missing)
}

// Export & Versions
public sealed record CreateExportRequest(
    Guid ProjectId,
    ExportFormat Format,
    SplitMode SplitMode = SplitMode.All,
    Guid? VersionId = null,
    bool IncludeMetadataColumns = false);

public sealed record ExportDto(
    Guid Id,
    Guid ProjectId,
    Guid? VersionId,
    ExportFormat Format,
    SplitMode SplitMode,
    long FileSize,
    int RecordCount,
    DateTimeOffset CreatedAt);

public sealed record VersionDto(
    Guid Id,
    Guid ProjectId,
    int Number,
    string? Note,
    int RecordCount,
    DateTimeOffset CreatedAt);

// Dashboard
public sealed record DailyCountDto(string Date, int Count);

public sealed record CollectedDatasetBriefDto(
    Guid SourceId,
    Guid ProjectId,
    string ProjectName,
    string Title,
    string Url,
    string Domain,
    string Platform,
    string Format,
    int RecordCount,
    DateTimeOffset CollectedAt);

public sealed record DashboardDto(
    int TotalDatasets,
    int TotalRecords,
    int RunningJobs,
    int TotalSources,
    IReadOnlyList<DailyCountDto> RecordsByDay,
    IReadOnlyList<DailyCountDto> JobsByDay,
    IReadOnlyDictionary<string, int> SourcesByMethod,
    IReadOnlyDictionary<string, int> SourcesByFormat,
    IReadOnlyList<AuditLogDto> RecentActivity,
    IReadOnlyList<ResearchJobSummaryDto> ActiveJobs,
    IReadOnlyList<ProjectSummaryDto> RecentProjects,
    IReadOnlyList<CollectedDatasetBriefDto>? RecentCollectedDatasets = null);

// History & API Usage
public sealed record AuditLogDto(
    Guid Id,
    Guid? UserId,
    string UserName,
    Guid? ProjectId,
    string Action,
    string EntityType,
    string? EntityId,
    string? DetailsJson,
    string? IpAddress,
    DateTimeOffset Timestamp,
    bool IsSystem);

public sealed record ApiUsageSummaryDto(
    ProviderKind Provider,
    int CallCount,
    int SuccessCount,
    int InputTokens,
    int OutputTokens,
    decimal TotalCredits);

public sealed record ApiUsageItemDto(
    Guid Id,
    ProviderKind Provider,
    string Operation,
    Guid? ProjectId,
    Guid? JobId,
    int InputTokens,
    int OutputTokens,
    decimal Credits,
    bool Success,
    int DurationMs,
    string? Error,
    DateTimeOffset Timestamp);

// Settings
public sealed record ResearchDefaultsDto(
    int DefaultMaxSources,
    int DefaultMaxDepth,
    int DefaultParallelism,
    int DefaultRequestDelayMs,
    bool DefaultRespectRobotsTxt,
    bool DefaultUseAiExtraction,
    bool ResumeInterruptedJobs,
    string GeminiModel);

// Upload
public sealed record UploadedFileItem(string FileName, string? ContentType, long Length, Stream Content);

// Per-Dataset Suitability & ML/DL Model Analysis
public sealed class DatasetSuitabilityDto
{
    public Guid SourceId { get; set; }
    public Guid ProjectId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string SourceUrl { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public DiscoveryMethod Platform { get; set; }
    public DocumentKind Format { get; set; }
    public string? License { get; set; }

    public int RowCount { get; set; }
    public int UniqueRowCount { get; set; }
    public int DuplicateCount { get; set; }
    public double DuplicatePercent { get; set; }

    public int ColumnCount { get; set; }
    public int NumericColumnCount { get; set; }
    public int CategoricalColumnCount { get; set; }
    public int TextColumnCount { get; set; }
    public int BooleanColumnCount { get; set; }
    public int DateColumnCount { get; set; }

    public double CompletenessPercent { get; set; }
    public double DiversityScore { get; set; }
    public string DiversityLabel { get; set; } = string.Empty;
    public string ScaleTier { get; set; } = string.Empty;

    public double SuitabilityScore { get; set; }
    public string SuitabilityTier { get; set; } = string.Empty;

    public string WhyChoose { get; set; } = string.Empty;
    public List<string> Pros { get; set; } = [];
    public List<string> Cons { get; set; } = [];

    public string PrimaryParadigm { get; set; } = "MachineLearning"; // MachineLearning | HybridMlAndDl | DeepLearning
    public string PrimaryParadigmTitle { get; set; } = string.Empty;
    public string ParadigmExplanation { get; set; } = string.Empty;
    public List<string> RecommendedModels { get; set; } = [];
    public List<string> ApplicableTasks { get; set; } = [];

    public string? InferredTargetColumn { get; set; }
    public string? TargetDistributionSummary { get; set; }
    public List<string> HighMissingColumns { get; set; } = [];
    public List<string> DropCandidateColumns { get; set; } = [];
}

public sealed record CollectedDatasetSummaryDto(
    Guid SourceId,
    Guid ProjectId,
    string ProjectName,
    string? ProjectTopic,
    SourceItemDto Source,
    IReadOnlyList<ColumnDefinition> Columns,
    DatasetSuitabilityDto Suitability,
    DateTimeOffset CollectedAt);
