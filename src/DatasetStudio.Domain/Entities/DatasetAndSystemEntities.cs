using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Domain.Entities;

/// <summary>Immutable raw record extracted directly from a fetched source.</summary>
public class RawRecord : BaseEntity
{
    public Guid ProjectId { get; set; }
    public Guid SourceId { get; set; }
    public Guid SourceFetchId { get; set; }
    public string DataJson { get; set; } = "{}";
    public ExtractorKind ExtractorKind { get; set; } = ExtractorKind.Manual;
    public string ContentHash { get; set; } = string.Empty;

    public Project? Project { get; set; }
    public Source? Source { get; set; }
    public SourceFetch? SourceFetch { get; set; }
}

/// <summary>Mutable processed dataset record, kept strictly separate from raw records.</summary>
public class DatasetRecord : BaseEntity
{
    public Guid ProjectId { get; set; }
    public Guid? SourceId { get; set; }
    public Guid? RawRecordId { get; set; }
    public string DataJson { get; set; } = "{}";
    public string ContentHash { get; set; } = string.Empty;
    public bool IsDuplicate { get; set; }
    public Guid? DuplicateOfId { get; set; }
    public DataSplit Split { get; set; } = DataSplit.None;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? UpdatedById { get; set; }

    public Project? Project { get; set; }
    public Source? Source { get; set; }
    public RawRecord? RawRecord { get; set; }
}

public class FilterRun : BaseEntity
{
    public Guid ProjectId { get; set; }
    public FilterRunKind Kind { get; set; } = FilterRunKind.Clean;
    public string PipelineJson { get; set; } = "[]";
    public int InputCount { get; set; }
    public int OutputCount { get; set; }
    public int RemovedCount { get; set; }
    public int ModifiedCount { get; set; }
    public Guid CreatedById { get; set; }
    public Guid? VersionBeforeId { get; set; }

    public Project? Project { get; set; }
}

public class QualityReport : BaseEntity
{
    public Guid ProjectId { get; set; }
    public int RecordCount { get; set; }
    public int DuplicateCount { get; set; }
    public double OverallScore { get; set; }
    public string ReportJson { get; set; } = "{}";
    public Guid CreatedById { get; set; }

    public Project? Project { get; set; }
}

public class DatasetVersion : BaseEntity
{
    public Guid ProjectId { get; set; }
    public int Number { get; set; }
    public string? Note { get; set; }
    public int RecordCount { get; set; }
    public string SchemaSnapshotJson { get; set; } = "[]";
    public string SnapshotPath { get; set; } = string.Empty;
    public Guid CreatedById { get; set; }

    public Project? Project { get; set; }
}

public class DatasetExport : BaseEntity
{
    public Guid ProjectId { get; set; }
    public Guid? VersionId { get; set; }
    public ExportFormat Format { get; set; } = ExportFormat.Csv;
    public SplitMode SplitMode { get; set; } = SplitMode.All;
    public string FilePath { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public int RecordCount { get; set; }
    public string OptionsJson { get; set; } = "{}";
    public Guid CreatedById { get; set; }

    public Project? Project { get; set; }
    public DatasetVersion? Version { get; set; }
}

public class AuditLog : BaseEntity
{
    public Guid? UserId { get; set; }
    public string UserName { get; set; } = "system";
    public Guid? ProjectId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? DetailsJson { get; set; }
    public string? IpAddress { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public bool IsSystem { get; set; }
}

public class ApiUsage : BaseEntity
{
    public ProviderKind Provider { get; set; }
    public string Operation { get; set; } = string.Empty;
    public Guid? JobId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? UserId { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public decimal Credits { get; set; }
    public bool Success { get; set; }
    public int DurationMs { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}

public class ProviderCredential : BaseEntity
{
    public Guid UserId { get; set; }
    public ProviderKind Provider { get; set; }
    public string EncryptedKey { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class AppSetting : BaseEntity
{
    public Guid? UserId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
