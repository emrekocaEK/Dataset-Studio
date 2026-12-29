using System.Text.Json;
using System.Text.Json.Serialization;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Domain.ValueObjects;

public sealed class ColumnDefinition
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ColumnDataType DataType { get; set; } = ColumnDataType.Text;

    public bool Required { get; set; }
    public string? Description { get; set; }
    public string? Selector { get; set; }
    public List<string> AllowedValues { get; set; } = [];
}

public sealed class ResearchOptions
{
    public List<string> Urls { get; set; } = [];
    public bool AutoDiscover { get; set; } = true;
    public bool AutoSchema { get; set; } = true;
    public int TargetDatasetCount { get; set; } = 5;
    public bool IncludeDatasetPlatforms { get; set; } = true;
    public bool IncludeWebSearch { get; set; } = true;
    public CollectionMode CollectionMode { get; set; } = CollectionMode.WebCollection;
    public DatasetDownloadMode DownloadMode { get; set; } = DatasetDownloadMode.FullDataset;
    public Guid? DatasetCandidateId { get; set; }
    public List<string> SelectedFileUrls { get; set; } = [];
    public Dictionary<string, string> FileSplitMap { get; set; } = [];
    public bool ConfirmLargeDownload { get; set; }
    public long MaxDownloadBytes { get; set; } = 1024L * 1024 * 1024;
    public int MaxSources { get; set; } = 200;
    public int MaxDepth { get; set; } = 1;
    public bool SameDomainOnly { get; set; } = true;
    public int MaxPagesPerDomain { get; set; } = 50;
    public int? DurationMinutes { get; set; }
    public bool UseAiExtraction { get; set; } = true;
    public bool UseFirecrawl { get; set; }
    public List<DocumentKind> AllowedFormats { get; set; } =
    [
        DocumentKind.Html,
        DocumentKind.Csv,
        DocumentKind.Json,
        DocumentKind.Jsonl,
        DocumentKind.Xlsx,
        DocumentKind.Pdf,
        DocumentKind.Parquet,
        DocumentKind.Zip
    ];
    public List<string> IncludeKeywords { get; set; } = [];
    public List<string> ExcludeKeywords { get; set; } = [];
    public List<string> UrlIncludePatterns { get; set; } = [];
    public List<string> UrlExcludePatterns { get; set; } = [];
    public int MinTextLength { get; set; }
    public bool RespectRobotsTxt { get; set; } = true;
    public int Parallelism { get; set; } = 3;
    public int RequestDelayMs { get; set; } = 500;
    public int MaxRetries { get; set; } = 3;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ExportFormat PreferredExportFormat { get; set; } = ExportFormat.Csv;

    public string? RecordContainerSelector { get; set; }

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static ResearchOptions FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ResearchOptions();
        return JsonSerializer.Deserialize<ResearchOptions>(json, JsonOptions) ?? new ResearchOptions();
    }
}
