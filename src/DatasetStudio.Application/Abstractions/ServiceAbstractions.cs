using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Abstractions;

public interface IProjectService
{
    Task<Result<IReadOnlyList<ProjectSummaryDto>>> ListAsync(bool includeArchived = false, string? search = null, CancellationToken ct = default);
    Task<Result<ProjectDetailDto>> GetDetailAsync(Guid projectId, CancellationToken ct = default);
    Task<Result<ProjectDetailDto>> CreateAsync(CreateProjectRequest request, CancellationToken ct = default);
    Task<Result<ProjectDetailDto>> UpdateAsync(Guid projectId, UpdateProjectRequest request, CancellationToken ct = default);
    Task<Result> DeleteAsync(Guid projectId, CancellationToken ct = default);
    Task<Result<DatasetSchema>> UpdateSchemaAsync(Guid projectId, IReadOnlyList<ColumnDefinition> columns, CancellationToken ct = default);
}

public interface IResearchJobService
{
    Task<Result<IReadOnlyList<ResearchJobSummaryDto>>> ListAsync(Guid? projectId = null, ResearchJobStatus? status = null, CancellationToken ct = default);
    Task<Result<ResearchJobSummaryDto>> GetAsync(Guid jobId, CancellationToken ct = default);
    Task<Result<ResearchJobSummaryDto>> CreateAndStartAsync(CreateResearchJobRequest request, CancellationToken ct = default);
    Task<Result> PauseAsync(Guid jobId, CancellationToken ct = default);
    Task<Result> ResumeAsync(Guid jobId, CancellationToken ct = default);
    Task<Result> StopAsync(Guid jobId, CancellationToken ct = default);
    Task<Result> RetryFailedAsync(Guid jobId, CancellationToken ct = default);
    Task<Result> ContinueAsync(Guid jobId, CancellationToken ct = default);
    Task<Result> DeleteAsync(Guid jobId, CancellationToken ct = default);
    Task<Result<JobProgressDto>> GetProgressAsync(Guid jobId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<JobEventDto>>> ListEventsAsync(Guid jobId, DateTimeOffset? after = null, int limit = 200, CancellationToken ct = default);
    Task<Result<IReadOnlyList<SourceItemDto>>> ListSourcesAsync(Guid jobId, SourceStatus? status = null, int page = 1, int pageSize = 100, CancellationToken ct = default);
}

public interface IImportService
{
    Task<Result<ResearchJobSummaryDto>> CreateImportJobAsync(Guid projectId, IReadOnlyList<UploadedFileItem> files, CancellationToken ct = default);
}

public interface IDiscoveryService
{
    Task<Result<DiscoveryResult>> SearchAsync(string topic, Guid? projectId = null, int maxResults = 15, CancellationToken ct = default);
    Task<Result<IReadOnlyList<DatasetCandidateDto>>> SearchCatalogAsync(string topic, IReadOnlyList<string>? requestedColumns = null, Guid? projectId = null, int maxResults = 20, CancellationToken ct = default);
    Task<Result<IReadOnlyList<DatasetCandidateDto>>> ListCandidatesAsync(string? topic = null, Guid? projectId = null, CancellationToken ct = default);
    Task<Result<DatasetPreviewDto>> PreviewCandidateAsync(Guid candidateId, int maxRows = 100, CancellationToken ct = default);
    Task<Result<DatasetCandidateDto>> ReviewCandidateAsync(Guid candidateId, CandidateReviewStatus status, CancellationToken ct = default);
    Task<Result<StartCandidateDownloadResult>> StartCandidateDownloadAsync(StartCandidateDownloadRequest request, CancellationToken ct = default);
    Task<Result<IReadOnlyList<ProviderCredentialStatus>>> GetSearchProviderStatusAsync(CancellationToken ct = default);
}

public interface IDatasetService
{
    Task<Result<IReadOnlyList<DatasetListItemDto>>> ListDatasetsAsync(CancellationToken ct = default);
    Task<Result<IReadOnlyList<CollectedDatasetSummaryDto>>> ListCollectedDatasetsAsync(Guid? projectId = null, CancellationToken ct = default);
    Task<Result> DeleteCollectedDatasetAsync(Guid sourceId, CancellationToken ct = default);
    Task<Result<DatasetGridResponseDto>> QueryGridAsync(RecordGridQuery query, CancellationToken ct = default);
    Task<Result<DatasetRecordRowDto>> UpdateCellAsync(Guid projectId, Guid recordId, string column, string? value, CancellationToken ct = default);
    Task<Result<DatasetRecordRowDto>> AddRowAsync(Guid projectId, Dictionary<string, string?> values, CancellationToken ct = default);
    Task<Result<int>> BulkDeleteAsync(Guid projectId, IReadOnlyCollection<Guid> recordIds, CancellationToken ct = default);
    Task<Result<int>> ClearTableAsync(Guid projectId, bool resetSchema = true, CancellationToken ct = default);
    Task<Result> DeleteColumnAsync(Guid projectId, string column, CancellationToken ct = default);
    Task<Result<RecordCompareDto>> CompareWithRawAsync(Guid projectId, Guid recordId, CancellationToken ct = default);
    Task<Result<(Stream Stream, string FileName, string ContentType)>> DownloadFilteredCsvAsync(RecordGridQuery query, CancellationToken ct = default);
    Task<Result<IReadOnlyList<SourceItemDto>>> ListSourcesAsync(Guid projectId, int page = 1, int pageSize = 100, CancellationToken ct = default);
    Task<Result<(Stream Stream, string FileName, string ContentType)>> DownloadRawFetchAsync(Guid fetchId, CancellationToken ct = default);
}

public interface ICleaningService
{
    Task<Result<CleaningResultDto>> PreviewAsync(Guid projectId, IReadOnlyList<CleaningStep> steps, int limit = 200, CancellationToken ct = default);
    Task<Result<CleaningResultDto>> ApplyAsync(Guid projectId, IReadOnlyList<CleaningStep> steps, bool createVersionFirst = true, CancellationToken ct = default);
    Task<Result<IReadOnlyList<FilterRun>>> ListRunsAsync(Guid projectId, CancellationToken ct = default);
}

public interface ISplitService
{
    Task<Result<SplitResultDto>> SplitAsync(SplitRequest request, CancellationToken ct = default);
}

public interface IQualityService
{
    Task<Result<QualityReportDto>> GenerateReportAsync(Guid projectId, CancellationToken ct = default);
    Task<Result<QualityReportDto>> GetReportAsync(Guid reportId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<QualityReportDto>>> ListReportsAsync(Guid projectId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<CollectedDatasetSummaryDto>>> GetProjectSuitabilityAsync(Guid projectId, bool forceRecompute = false, CancellationToken ct = default);
}

public interface IExportService
{
    Task<Result<ExportDto>> CreateExportAsync(CreateExportRequest request, CancellationToken ct = default);
    Task<Result<IReadOnlyList<ExportDto>>> ListExportsAsync(Guid projectId, CancellationToken ct = default);
    Task<Result<(Stream Stream, string FileName, string ContentType)>> OpenExportAsync(Guid exportId, CancellationToken ct = default);
}

public interface IVersionService
{
    Task<Result<VersionDto>> CreateVersionAsync(Guid projectId, string? note, CancellationToken ct = default);
    Task<Result<IReadOnlyList<VersionDto>>> ListVersionsAsync(Guid projectId, CancellationToken ct = default);
    Task<Result> RestoreVersionAsync(Guid versionId, CancellationToken ct = default);
    Task<Result<(Stream Stream, string FileName, string ContentType)>> OpenVersionAsync(Guid versionId, CancellationToken ct = default);
}

public interface IDashboardService
{
    Task<Result<DashboardDto>> GetDashboardAsync(CancellationToken ct = default);
}

public interface IHistoryService
{
    Task<Result<PagedResult<AuditLogDto>>> QueryAuditLogsAsync(AuditLogQuery query, CancellationToken ct = default);
    Task<Result<(IReadOnlyList<ApiUsageSummaryDto> Summary, IReadOnlyList<ApiUsageItemDto> Items)>> GetApiUsageAsync(int days = 30, CancellationToken ct = default);
}

public interface ISettingsService
{
    Task<Result<IReadOnlyList<ProviderCredentialStatus>>> GetProviderStatusesAsync(CancellationToken ct = default);
    Task<Result> SaveProviderKeyAsync(ProviderKind provider, string plainKey, CancellationToken ct = default);
    Task<Result> RemoveProviderKeyAsync(ProviderKind provider, CancellationToken ct = default);
    Task<Result<(bool Ok, string? Error)>> TestProviderAsync(ProviderKind provider, string? candidateKey = null, CancellationToken ct = default);
    Task<Result<ResearchDefaultsDto>> GetDefaultsAsync(CancellationToken ct = default);
    Task<Result> SaveDefaultsAsync(ResearchDefaultsDto defaults, CancellationToken ct = default);
    Task<Result<string>> GetThemeAsync(CancellationToken ct = default);
    Task<Result> SaveThemeAsync(string theme, CancellationToken ct = default);
}
