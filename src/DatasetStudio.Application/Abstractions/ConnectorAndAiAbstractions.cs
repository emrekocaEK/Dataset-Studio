using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Abstractions;

public sealed record FetchOptions(
    int TimeoutSeconds = 30,
    long MaxBytes = 25 * 1024 * 1024,
    string UserAgent = "DatasetStudio/1.0");

public sealed class FetchResult
{
    public bool Success { get; init; }
    public int? StatusCode { get; init; }
    public string? ContentType { get; init; }
    public byte[] Content { get; init; } = [];
    public string FinalUrl { get; init; } = string.Empty;
    public int DurationMs { get; init; }
    public string? Error { get; init; }
    public bool IsTransient { get; init; }
}

public interface IWebFetcher
{
    Task<FetchResult> FetchAsync(Uri uri, FetchOptions? options = null, CancellationToken ct = default);
}

public interface IRobotsPolicy
{
    Task<bool> IsAllowedAsync(Uri uri, string userAgent = "DatasetStudio", CancellationToken ct = default);
}

public interface IUrlNormalizer
{
    bool TryNormalize(string rawUrl, out string normalizedUrl, out string domain);
    string ResolveAbsolute(Uri baseUri, string relativeOrAbsolute);
}

public sealed record ScrapeResult(
    bool Success,
    string? Html,
    string? Markdown,
    int? StatusCode,
    int DurationMs,
    string? Error);

public interface IScrapeProvider
{
    Task<ScrapeResult> ScrapeAsync(string url, Guid userId, Guid? projectId = null, Guid? jobId = null, CancellationToken ct = default);
    Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default);
}

public interface IKaggleKeyTester
{
    Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default);
}

public sealed record SearchHit(
    string Url,
    string Title,
    string Snippet,
    double Score,
    ProviderKind Provider,
    DiscoveryMethod? Method = null);

public sealed record SearchContext(Guid UserId, Guid? ProjectId = null, Guid? JobId = null);

public sealed record SearchResult(
    bool Success,
    IReadOnlyList<SearchHit> Hits,
    ProviderKind Provider,
    string? Error,
    string? ErrorCode = null);

public interface ISearchProvider
{
    ProviderKind Kind { get; }
    Task<SearchResult> SearchAsync(string query, int maxResults, SearchContext context, CancellationToken ct = default);
    Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default);
}

public sealed record DiscoveryResult(
    bool Success,
    IReadOnlyList<SearchHit> Hits,
    IReadOnlyList<ProviderKind> ProvidersUsed,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<DatasetCandidateInfo>? Candidates = null);

public sealed record DatasetCandidateInfo(
    string CanonicalKey,
    DiscoveryMethod Platform,
    string ExternalId,
    string Title,
    string DatasetPageUrl,
    string? PrimaryDownloadUrl,
    string? Description,
    DatasetModality Modality,
    DocumentKind PrimaryFormat,
    long? TotalSizeBytes,
    long? EstimatedRowCount,
    IReadOnlyList<ColumnDefinition> Columns,
    IReadOnlyList<DatasetCandidateFile> Files,
    IReadOnlyList<string> Tags,
    IReadOnlyList<Dictionary<string, string?>> SampleRows,
    string? License,
    bool RequiresAuth,
    double PopularityHint = 0.0,
    DatasetRelevance Relevance = DatasetRelevance.PartialMatch,
    double RelevanceScore = 0.5,
    string? RelevanceReason = null);

public interface IDatasetCatalogProvider
{
    DiscoveryMethod Platform { get; }
    Task<IReadOnlyList<DatasetCandidateInfo>> SearchCatalogAsync(
        IReadOnlyList<string> queries,
        int maxResults,
        Guid userId,
        CancellationToken ct = default);
}

public interface ISourceDiscoveryService
{
    Task<DiscoveryResult> DiscoverAsync(string topic, IReadOnlyList<ColumnDefinition>? columns, int maxResults, SearchContext context, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetCandidateInfo>> DiscoverCatalogAsync(string topic, IReadOnlyList<ColumnDefinition>? requestedColumns, int maxResults, SearchContext context, CancellationToken ct = default);
}

public interface IDatasetPreviewService
{
    Task<DatasetStudio.Application.Dtos.DatasetPreviewDto> PreviewAsync(
        DatasetStudio.Domain.Entities.DatasetCandidate candidate,
        Guid userId,
        int maxRows = 100,
        CancellationToken ct = default);
}

public sealed record AiExtractionContext(
    Guid UserId,
    Guid? ProjectId = null,
    Guid? JobId = null,
    string? SourceUrl = null,
    string? Topic = null);

public sealed record AiExtractionResult(
    bool Success,
    IReadOnlyList<Dictionary<string, string?>> Records,
    int InputTokens,
    int OutputTokens,
    string? Error,
    string? ErrorCode = null);

public interface IAiExtractionProvider
{
    Task<AiExtractionResult> ExtractRecordsAsync(
        string content,
        IReadOnlyList<ColumnDefinition> columns,
        AiExtractionContext context,
        CancellationToken ct = default);

    Task<AiExtractionResult> ExtractAutoSchemaRecordsAsync(
        string content,
        AiExtractionContext context,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> ExpandDatasetQueriesAsync(
        string topic,
        Guid userId,
        CancellationToken ct = default);

    Task<Dictionary<string, string>?> MapHeadersAsync(
        IReadOnlyList<string> sourceHeaders,
        IReadOnlyList<ColumnDefinition> targetColumns,
        AiExtractionContext context,
        CancellationToken ct = default);

    Task<(bool Ok, string? Error)> TestKeyAsync(string apiKey, CancellationToken ct = default);
}

public sealed class ParsedTable
{
    public List<string> Headers { get; set; } = [];
    public List<List<string?>> Rows { get; set; } = [];
}

public sealed class ParsedDocument
{
    public DocumentKind Kind { get; set; } = DocumentKind.Unknown;
    public string? Title { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? RawHtml { get; set; }
    public List<ParsedTable> Tables { get; set; } = [];
    public List<string> Links { get; set; } = [];
    public List<string> JsonLd { get; set; } = [];
}

public interface IDocumentTypeDetector
{
    DocumentKind Detect(string? urlOrFileName, string? contentType, ReadOnlySpan<byte> headerBytes);
}

public interface IDocumentParser
{
    bool CanParse(DocumentKind kind);
    ParsedDocument Parse(byte[] content, Uri? baseUrl = null);
}

public sealed record ExtractedRecord(
    Dictionary<string, string?> Values,
    ExtractorKind ExtractorKind,
    IReadOnlyList<ColumnDefinition>? DiscoveredColumns = null);

public sealed record ExtractionContext(
    Guid UserId,
    Guid ProjectId,
    Guid JobId,
    string SourceUrl,
    string? Topic,
    ResearchOptions Options,
    string? MarkdownContent = null);

public interface IRecordExtractor
{
    Task<IReadOnlyList<ExtractedRecord>> ExtractAsync(
        ParsedDocument document,
        IReadOnlyList<ColumnDefinition> columns,
        ExtractionContext context,
        CancellationToken ct = default);
}

public sealed record ExportRow(
    Guid RecordId,
    string? SourceUrl,
    DataSplit Split,
    IReadOnlyDictionary<string, string?> Values);

public sealed record ExportWriteOptions(
    bool IncludeMetadataColumns = false,
    string? SheetName = "Dataset");

public interface IDatasetExporter
{
    ExportFormat Format { get; }
    string Extension { get; }
    string ContentType { get; }
    Task WriteAsync(
        IAsyncEnumerable<ExportRow> rows,
        IReadOnlyList<ColumnDefinition> columns,
        ExportWriteOptions options,
        Stream output,
        CancellationToken ct = default);
}
