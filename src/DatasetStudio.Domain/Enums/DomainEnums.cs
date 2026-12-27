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
    Import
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
    Upload
}

public enum SourceStatus
{
    Pending,
    Fetching,
    Done,
    Failed,
    Skipped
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
    Text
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
    Manual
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
    Firecrawl
}
