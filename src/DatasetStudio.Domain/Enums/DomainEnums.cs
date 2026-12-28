namespace DatasetStudio.Domain.Enums;

public enum ColumnDataType
{
    Text,
    Integer,
    Decimal,
    Boolean,
    Date,
    Url,
    Email,
    Category
}

public enum JobKind
{
    Research,
    Import,
    DatasetDownload,
    WebCollection
}

public enum ResearchJobStatus
{
    Queued,
    Running,
    Paused,
    Stopped,
    Completed,
    Failed
}

public enum RequestedAction
{
    None,
    Pause,
    Stop
}

public enum EventLevel
{
    Info,
    Success,
    Warning,
    Error
}

public enum DiscoveryMethod
{
    UserInput,
    Crawl,
    Tavily,
    Firecrawl,
    GeminiSearch,
    HuggingFace,
    GitHub,
    Upload,
    Kaggle,
    Uci,
    Zenodo
}

public enum SourceStatus
{
    Pending,
    Fetching,
    Done,
    Failed,
    Skipped,
    NoData
}

public enum DocumentKind
{
    Unknown,
    Html,
    Csv,
    Json,
    Jsonl,
    Xlsx,
    Pdf,
    Parquet,
    Text,
    Zip
}

public enum FetchMethod
{
    Http,
    Firecrawl,
    Upload
}

public enum ExtractorKind
{
    HtmlTable,
    JsonLd,
    Selector,
    Csv,
    Json,
    Jsonl,
    Xlsx,
    PdfText,
    Parquet,
    Ai,
    Manual,
    ZipArchive
}

public enum DataSplit
{
    None,
    Train,
    Validation,
    Test
}

public enum FilterRunKind
{
    Clean,
    Dedupe,
    Split
}

public enum ExportFormat
{
    Csv,
    Jsonl,
    Parquet,
    Xlsx
}

public enum SplitMode
{
    All,
    Train,
    Validation,
    Test,
    SeparateFilesZip
}

public enum ProviderKind
{
    Gemini,
    Tavily,
    Firecrawl,
    Kaggle
}

public enum CollectionMode
{
    ReadyDatasets,
    WebCollection,
    UserFiles
}

public enum DatasetDownloadMode
{
    PreviewOnly,
    FullDataset,
    SelectedFiles
}

public enum DatasetRelevance
{
    HighMatch,
    PartialMatch,
    Irrelevant
}

public enum DatasetModality
{
    Tabular,
    Text,
    Image,
    Multimodal,
    Unknown
}

public enum CandidateReviewStatus
{
    Discovered,
    Previewed,
    Approved,
    Downloading,
    Completed,
    Rejected,
    Failed
}

public enum SourceProcessingStage
{
    Discovered,
    DownloadStarted,
    DownloadCompleted,
    Parsing,
    Parsed,
    NoDataFound,
    Validating,
    Completed,
    Failed
}
