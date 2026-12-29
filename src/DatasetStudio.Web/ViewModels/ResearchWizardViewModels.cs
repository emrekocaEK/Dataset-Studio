using System.ComponentModel.DataAnnotations;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Web.ViewModels;

public sealed class ResearchWizardViewModel
{
    // Project selection / inline creation
    public string ProjectMode { get; set; } = "existing"; // "existing" | "new"
    public Guid? ProjectId { get; set; }

    [MaxLength(200)]
    public string? NewProjectName { get; set; }

    [MaxLength(2000)]
    public string? NewProjectDescription { get; set; }

    [Required(ErrorMessage = "Job name is required.")]
    [MaxLength(250)]
    public string JobName { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? Topic { get; set; }

    // Schema columns (auto-discovery or manual JSON array of ColumnDefinition)
    public string SchemaMode { get; set; } = "auto"; // "auto" | "custom"
    public bool QuickAutoLaunch { get; set; }
    public string ColumnsJson { get; set; } = "[]";
    public bool SaveSchemaChanges { get; set; } = true;

    // Sources & MVP Limits
    public string? UrlsText { get; set; }
    public bool AutoDiscover { get; set; } = true;
    public bool IncludeDatasetPlatforms { get; set; } = true;
    public bool IncludeWebSearch { get; set; } = true;

    [Range(0, 100)]
    public int TargetDatasetCount { get; set; } = 5;

    [Range(1, 5000)]
    public int MaxSources { get; set; } = 200;

    [Range(0, 5)]
    public int MaxDepth { get; set; } = 0;

    [Range(1, 1000)]
    public int MaxPagesPerDomain { get; set; } = 50;

    public bool SameDomainOnly { get; set; } = true;

    // Preferences
    public string DurationPreset { get; set; } = "15"; // "5"|"15"|"30"|"60"|"180"|"custom"|"unlimited"

    [Range(1, 1440)]
    public int? CustomDurationMinutes { get; set; } = 60;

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

    public bool UseAiExtraction { get; set; } = true;
    public bool UseFirecrawl { get; set; }
    public bool RespectRobotsTxt { get; set; } = true;

    [Range(1, 16)]
    public int Parallelism { get; set; } = 3;

    [Range(0, 60000)]
    public int RequestDelayMs { get; set; } = 500;

    [Range(0, 10)]
    public int MaxRetries { get; set; } = 3;

    public ExportFormat PreferredExportFormat { get; set; } = ExportFormat.Csv;

    // Advanced Filters
    public string? IncludeKeywordsText { get; set; }
    public string? ExcludeKeywordsText { get; set; }
    public string? UrlIncludePatternsText { get; set; }
    public string? UrlExcludePatternsText { get; set; }

    [Range(0, 100000)]
    public int MinTextLength { get; set; }

    [MaxLength(500)]
    public string? RecordContainerSelector { get; set; }

    // Reference data for rendering
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public Dictionary<Guid, string> ProjectSchemasJson { get; set; } = [];
    public string? LoadError { get; set; }
}
