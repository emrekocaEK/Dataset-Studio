using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Abstractions;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken ct = default);
    Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken ct = default);
}

public interface IProjectRepository
{
    Task<Project?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<Project>> ListAsync(Guid? ownerId, bool includeArchived = false, string? search = null, CancellationToken ct = default);
    Task<int> CountAsync(Guid? ownerId, bool includeArchived = false, CancellationToken ct = default);
    Task AddAsync(Project project, CancellationToken ct = default);
    void Update(Project project);
    void Remove(Project project);
}

public interface ISchemaRepository
{
    Task<DatasetSchema?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<DatasetSchema?> GetLatestAsync(Guid projectId, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetSchema>> ListByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<bool> ExistsAsync(Guid schemaId, Guid? projectId = null, CancellationToken ct = default);
    Task AddAsync(DatasetSchema schema, CancellationToken ct = default);
}

public sealed record JobCounterDelta(
    int Discovered = 0,
    int Processed = 0,
    int Succeeded = 0,
    int Failed = 0,
    int Records = 0);

public interface IResearchJobRepository
{
    Task<ResearchJob?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<ResearchJob>> ListAsync(Guid? ownerId, Guid? projectId = null, ResearchJobStatus? status = null, int limit = 100, CancellationToken ct = default);
    Task<int> CountByStatusAsync(Guid? ownerId, ResearchJobStatus status, CancellationToken ct = default);
    Task AddAsync(ResearchJob job, CancellationToken ct = default);
    void Update(ResearchJob job);
    Task<Guid?> TryClaimNextAsync(string instanceId, int leaseSeconds, CancellationToken ct = default);
    Task<bool> RenewLeaseAsync(Guid jobId, string instanceId, int leaseSeconds, long elapsedDeltaSeconds, CancellationToken ct = default);
    Task ReleaseAsync(Guid jobId, string instanceId, ResearchJobStatus newStatus, string? stopReason = null, string? lastError = null, CancellationToken ct = default);
    Task RequestActionAsync(Guid jobId, RequestedAction action, CancellationToken ct = default);
    Task<RequestedAction> GetRequestedActionAsync(Guid jobId, CancellationToken ct = default);
    Task IncrementCountersAsync(Guid jobId, JobCounterDelta delta, CancellationToken ct = default);
    Task MarkSeededAsync(Guid jobId, CancellationToken ct = default);
    Task<int> RecoverOrphanedJobsAsync(bool resumeInterrupted, CancellationToken ct = default);
    Task<int> DeleteByIdAsync(Guid jobId, CancellationToken ct = default);
    Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default);
}

public interface IJobEventRepository
{
    Task AddAsync(JobEvent evt, CancellationToken ct = default);
    Task<IReadOnlyList<JobEvent>> ListByJobAsync(Guid jobId, DateTimeOffset? after = null, int limit = 200, CancellationToken ct = default);
}

public interface ISourceRepository
{
    Task<Source?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<bool> AddIfNewAsync(Source source, CancellationToken ct = default);
    Task<Source?> ClaimNextPendingAsync(Guid jobId, string instanceId, int lockSeconds, int maxAttempts, CancellationToken ct = default);
    Task<IReadOnlyList<Source>> ListByJobAsync(Guid jobId, SourceStatus? status = null, int page = 1, int pageSize = 100, CancellationToken ct = default);
    Task<IReadOnlyList<Source>> ListByProjectAsync(Guid projectId, int page = 1, int pageSize = 100, CancellationToken ct = default);
    Task<int> CountAsync(Guid? ownerId = null, Guid? jobId = null, Guid? projectId = null, SourceStatus? status = null, CancellationToken ct = default);
    Task<int> CountByDomainAsync(Guid jobId, string domain, CancellationToken ct = default);
    Task<int> ResetStaleFetchingAsync(Guid? jobId = null, CancellationToken ct = default);
    Task<int> ResetFailedForRetryAsync(Guid jobId, CancellationToken ct = default);
    Task AddFetchAsync(SourceFetch fetch, CancellationToken ct = default);
    Task<SourceFetch?> GetLatestFetchAsync(Guid sourceId, CancellationToken ct = default);
    Task<SourceFetch?> GetFetchByIdAsync(Guid fetchId, CancellationToken ct = default);
    void Update(Source source);
    Task<IReadOnlyDictionary<DiscoveryMethod, int>> CountByDiscoveryMethodAsync(Guid? ownerId, bool onlyAddedTables = true, CancellationToken ct = default);
    Task<IReadOnlyDictionary<DocumentKind, int>> CountByDocumentKindAsync(Guid? ownerId, bool onlyAddedTables = true, CancellationToken ct = default);
    Task<SourceFetch?> FindVerifiedCachedFetchAsync(Guid? projectId, string? normalizedUrl, string? expectedChecksum, CancellationToken ct = default);
    Task<Source?> FindExistingInProjectAsync(Guid projectId, Guid? candidateId, IReadOnlyCollection<string> normalizedUrls, CancellationToken ct = default);
    Task<int> DeleteByIdAsync(Guid sourceId, CancellationToken ct = default);
    Task<IReadOnlyList<Source>> ListCompletedDatasetsAsync(Guid? ownerId, Guid? projectId = null, CancellationToken ct = default);
}

public interface IDatasetCandidateRepository
{
    Task<DatasetCandidate?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<DatasetCandidate?> GetByCanonicalKeyAsync(Guid ownerId, string canonicalKey, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetCandidate>> ListByOwnerAsync(Guid ownerId, string? topic = null, Guid? projectId = null, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetCandidate>> UpsertRangeAsync(Guid ownerId, IReadOnlyList<DatasetCandidate> candidates, CancellationToken ct = default);
    void Update(DatasetCandidate candidate);
    Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default);
}

public interface IRawRecordRepository
{
    Task AddRangeAsync(IEnumerable<RawRecord> records, CancellationToken ct = default);
    Task<RawRecord?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<int> CountByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<int> DeleteBySourceAsync(Guid projectId, Guid sourceId, CancellationToken ct = default);
}

public sealed class RecordGridQuery
{
    public Guid ProjectId { get; set; }
    public Guid? SourceId { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public string? SortColumn { get; set; }
    public bool SortDesc { get; set; }
    public string? Search { get; set; }
    public Dictionary<string, string> ColumnFilters { get; set; } = [];
    public DataSplit? Split { get; set; }
    public bool? OnlyDuplicates { get; set; }
}

public interface IDatasetRecordRepository
{
    Task AddRangeAsync(IEnumerable<DatasetRecord> records, CancellationToken ct = default);
    Task<DatasetRecord?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<PagedResult<DatasetRecord>> QueryGridAsync(RecordGridQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetRecord>> ListAllByProjectAsync(Guid projectId, DataSplit? split = null, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetRecord>> ListBatchAfterAsync(Guid projectId, Guid? sourceId, DataSplit? split, DateTimeOffset? afterCreatedAt, Guid? afterId, int batchSize, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetRecord>> ListBySourceAsync(Guid projectId, Guid sourceId, int maxRows = 50_000, CancellationToken ct = default);
    IAsyncEnumerable<DatasetRecord> StreamByProjectAsync(Guid projectId, DataSplit? split = null, CancellationToken ct = default);
    Task<int> CountAsync(Guid? ownerId = null, Guid? projectId = null, CancellationToken ct = default);
    Task<int> DeleteByIdsAsync(Guid projectId, IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    Task<int> DeleteByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<int> DeleteBySourceAsync(Guid projectId, Guid sourceId, CancellationToken ct = default);
    Task<int> DropJsonKeyAsync(Guid projectId, string column, CancellationToken ct = default);
    Task ReplaceAllForProjectAsync(Guid projectId, IReadOnlyList<DatasetRecord> newRecords, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, string>> GetSourceUrlsAsync(IEnumerable<Guid> rawRecordIds, CancellationToken ct = default);
    Task<IReadOnlyDictionary<DateOnly, int>> CountByDayAsync(Guid? ownerId, int days, CancellationToken ct = default);
    void Update(DatasetRecord record);
}

public interface IFilterRunRepository
{
    Task AddAsync(FilterRun run, CancellationToken ct = default);
    Task<IReadOnlyList<FilterRun>> ListByProjectAsync(Guid projectId, int limit = 50, CancellationToken ct = default);
}

public interface IQualityReportRepository
{
    Task AddAsync(QualityReport report, CancellationToken ct = default);
    Task<QualityReport?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<QualityReport>> ListByProjectAsync(Guid projectId, int limit = 30, CancellationToken ct = default);
}

public interface IDatasetVersionRepository
{
    Task AddAsync(DatasetVersion version, CancellationToken ct = default);
    Task<DatasetVersion?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetVersion>> ListByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<int> GetNextVersionNumberAsync(Guid projectId, CancellationToken ct = default);
}

public interface IExportRepository
{
    Task AddAsync(DatasetExport export, CancellationToken ct = default);
    Task<DatasetExport?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetExport>> ListByProjectAsync(Guid projectId, CancellationToken ct = default);
}

public sealed class AuditLogQuery
{
    public Guid? UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public string? Action { get; set; }
    public string? EntityType { get; set; }
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public interface IAuditLogRepository
{
    Task AddAsync(AuditLog log, CancellationToken ct = default);
    Task<PagedResult<AuditLog>> QueryAsync(AuditLogQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<AuditLog>> ListRecentAsync(Guid? ownerId, int count = 10, CancellationToken ct = default);
}

public interface IApiUsageRepository
{
    Task AddAsync(ApiUsage usage, CancellationToken ct = default);
    Task<IReadOnlyList<ApiUsage>> ListRecentAsync(Guid? userId, int days = 30, int limit = 200, CancellationToken ct = default);
}
