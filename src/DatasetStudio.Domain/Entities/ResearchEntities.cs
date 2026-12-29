using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Domain.Entities;

public class ResearchJob : BaseEntity
{
    public Guid ProjectId { get; set; }
    public Guid? SchemaId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Topic { get; set; }
    public JobKind Kind { get; set; } = JobKind.Research;
    public ResearchJobStatus Status { get; set; } = ResearchJobStatus.Queued;
    public RequestedAction RequestedAction { get; set; } = RequestedAction.None;
    public string OptionsJson { get; set; } = "{}";
    public Guid CreatedById { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long ElapsedSeconds { get; set; }
    public int DiscoveredCount { get; set; }
    public int ProcessedCount { get; set; }
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public int RecordCount { get; set; }
    public bool IsSeeded { get; set; }
    public string? StopReason { get; set; }
    public string? LastError { get; set; }
    public string? OwnerInstanceId { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public int RetryCount { get; set; }
    public uint Version { get; set; }

    public Project? Project { get; set; }
    public DatasetSchema? Schema { get; set; }
    public ICollection<JobEvent> Events { get; set; } = [];
    public ICollection<Source> Sources { get; set; } = [];

    public ResearchOptions GetOptions() => ResearchOptions.FromJson(OptionsJson);
    public void SetOptions(ResearchOptions options) => OptionsJson = options.ToJson();
}

public class JobEvent : BaseEntity
{
    public Guid JobId { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public EventLevel Level { get; set; } = EventLevel.Info;
    public string Message { get; set; } = string.Empty;
    public string? Url { get; set; }

    public ResearchJob? Job { get; set; }
}

public class Source : BaseEntity
{
    public Guid ProjectId { get; set; }
    public Guid JobId { get; set; }
    public string Url { get; set; } = string.Empty;
    public string NormalizedUrl { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public DiscoveryMethod DiscoveryMethod { get; set; } = DiscoveryMethod.UserInput;
    public int Depth { get; set; }
    public SourceStatus Status { get; set; } = SourceStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LockedBy { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public string? ContentType { get; set; }
    public DocumentKind DocumentKind { get; set; } = DocumentKind.Unknown;
    public string? Title { get; set; }
    public string? LastError { get; set; }
    public int RecordCount { get; set; }
    public SourceProcessingStage ProcessingStage { get; set; } = SourceProcessingStage.Discovered;
    public CollectionMode CollectionMode { get; set; } = CollectionMode.WebCollection;
    public DatasetDownloadMode DownloadMode { get; set; } = DatasetDownloadMode.FullDataset;
    public Guid? DatasetCandidateId { get; set; }
    public string? SplitHint { get; set; }
    public long? ExpectedSizeBytes { get; set; }
    public long? ExpectedRowCount { get; set; }
    public int? VerifiedRowCount { get; set; }
    public int MalformedRowCount { get; set; }
    public string? License { get; set; }
    public string? OriginalFileName { get; set; }
    public string ColumnsJson { get; set; } = "[]";
    public string SuitabilityJson { get; set; } = "{}";

    public Project? Project { get; set; }
    public ResearchJob? Job { get; set; }
    public DatasetCandidate? DatasetCandidate { get; set; }
    public ICollection<SourceFetch> Fetches { get; set; } = [];

    public List<ColumnDefinition> GetColumns()
    {
        if (string.IsNullOrWhiteSpace(ColumnsJson))
            return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<ColumnDefinition>>(ColumnsJson, ResearchOptions.JsonOptions) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    public void SetColumns(IReadOnlyList<ColumnDefinition> columns)
    {
        ColumnsJson = System.Text.Json.JsonSerializer.Serialize(columns ?? [], ResearchOptions.JsonOptions);
    }
}

public class SourceFetch : BaseEntity
{
    public Guid SourceId { get; set; }
    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.UtcNow;
    public int? HttpStatus { get; set; }
    public string? ContentType { get; set; }
    public long ByteSize { get; set; }
    public long BytesDownloaded { get; set; }
    public long? TotalBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? ETag { get; set; }
    public bool IsPartial { get; set; }
    public bool ReusedCachedFile { get; set; }
    public string? StoragePath { get; set; }
    public int DurationMs { get; set; }
    public FetchMethod FetchMethod { get; set; } = FetchMethod.Http;
    public string? Error { get; set; }

    public Source? Source { get; set; }
}
