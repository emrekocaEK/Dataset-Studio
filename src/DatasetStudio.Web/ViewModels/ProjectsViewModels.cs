using System.ComponentModel.DataAnnotations;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Web.ViewModels;

public sealed class ProjectsIndexViewModel
{
    public IReadOnlyList<ProjectSummaryDto> Projects { get; set; } = [];
    public string? Search { get; set; }
    public bool ShowArchived { get; set; }
    public bool OpenCreateModal { get; set; }
    public string? ErrorMessage { get; set; }
    public CreateProjectFormModel CreateForm { get; set; } = new();
}

public sealed class CreateProjectFormModel
{
    [Required(ErrorMessage = "Project name is required.")]
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(2000)]
    public string? Description { get; set; }

    [MaxLength(500)]
    public string? Topic { get; set; }

    public string TemplateKey { get; set; } = "auto";
}

public sealed class EditProjectFormModel
{
    [Required(ErrorMessage = "Project name is required.")]
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(2000)]
    public string? Description { get; set; }

    [MaxLength(500)]
    public string? Topic { get; set; }

    public bool IsArchived { get; set; }
}

public sealed class ProjectDetailsViewModel
{
    public ProjectDetailDto? Project { get; set; }
    public IReadOnlyList<CollectedDatasetSummaryDto> CollectedDatasets { get; set; } = [];
    public IReadOnlyList<ResearchJobSummaryDto> Jobs { get; set; } = [];
    public IReadOnlyList<VersionDto> Versions { get; set; } = [];
    public IReadOnlyList<ExportDto> Exports { get; set; } = [];
    public IReadOnlyList<AuditLogDto> Activity { get; set; } = [];
    public string ActiveTab { get; set; } = "overview";
    public string ColumnsJson { get; set; } = "[]";
    public string? ErrorMessage { get; set; }
    public EditProjectFormModel EditForm { get; set; } = new();
}

public sealed class UpdateSchemaRequestModel
{
    public List<ColumnDefinition> Columns { get; set; } = [];
}

public static class SchemaTemplates
{
    public static readonly IReadOnlyList<string> Keys = ["auto", "products", "articles", "companies", "jobs", "blank"];

    public static List<ColumnDefinition> Get(string? templateKey)
    {
        return (templateKey?.Trim().ToLowerInvariant()) switch
        {
            "auto" => [],
            "products" =>
            [
                new() { Name = "name", DisplayName = "Product Name", DataType = ColumnDataType.Text, Required = true, Description = "Full product title or model name" },
                new() { Name = "price", DisplayName = "Price", DataType = ColumnDataType.Decimal, Required = true, Description = "Numeric unit price without currency symbol" },
                new() { Name = "currency", DisplayName = "Currency", DataType = ColumnDataType.Category, Description = "ISO currency code", AllowedValues = ["USD", "EUR", "TRY", "GBP"] },
                new() { Name = "rating", DisplayName = "Rating", DataType = ColumnDataType.Decimal, Description = "Customer rating score (e.g. 4.5)" },
                new() { Name = "category", DisplayName = "Category", DataType = ColumnDataType.Text, Description = "Product category or department" },
                new() { Name = "url", DisplayName = "Product URL", DataType = ColumnDataType.Url, Description = "Canonical product page URL" }
            ],
            "articles" =>
            [
                new() { Name = "title", DisplayName = "Title", DataType = ColumnDataType.Text, Required = true, Description = "Headline or article title" },
                new() { Name = "author", DisplayName = "Author", DataType = ColumnDataType.Text, Description = "Writer or publication author" },
                new() { Name = "published_date", DisplayName = "Published Date", DataType = ColumnDataType.Date, Description = "Publication date (YYYY-MM-DD)" },
                new() { Name = "summary", DisplayName = "Summary", DataType = ColumnDataType.Text, Description = "Short abstract or lead paragraph" },
                new() { Name = "category", DisplayName = "Topic / Tag", DataType = ColumnDataType.Text, Description = "Primary article category or tag" },
                new() { Name = "url", DisplayName = "Article URL", DataType = ColumnDataType.Url, Required = true, Description = "Direct link to the article" }
            ],
            "companies" =>
            [
                new() { Name = "name", DisplayName = "Company Name", DataType = ColumnDataType.Text, Required = true, Description = "Official company name" },
                new() { Name = "industry", DisplayName = "Industry", DataType = ColumnDataType.Text, Description = "Primary sector or industry" },
                new() { Name = "location", DisplayName = "Location", DataType = ColumnDataType.Text, Description = "Headquarters city and country" },
                new() { Name = "employee_count", DisplayName = "Employees", DataType = ColumnDataType.Integer, Description = "Approximate number of employees" },
                new() { Name = "website", DisplayName = "Website", DataType = ColumnDataType.Url, Description = "Official company homepage URL" },
                new() { Name = "contact_email", DisplayName = "Email", DataType = ColumnDataType.Email, Description = "Public contact email if available" }
            ],
            "jobs" =>
            [
                new() { Name = "title", DisplayName = "Job Title", DataType = ColumnDataType.Text, Required = true, Description = "Role or position title" },
                new() { Name = "company", DisplayName = "Company", DataType = ColumnDataType.Text, Required = true, Description = "Hiring organization name" },
                new() { Name = "location", DisplayName = "Location", DataType = ColumnDataType.Text, Description = "Office city, country, or region" },
                new() { Name = "salary", DisplayName = "Salary", DataType = ColumnDataType.Text, Description = "Advertised compensation range" },
                new() { Name = "is_remote", DisplayName = "Remote", DataType = ColumnDataType.Boolean, Description = "Whether the role supports remote work" },
                new() { Name = "url", DisplayName = "Listing URL", DataType = ColumnDataType.Url, Description = "Direct link to the job posting" }
            ],
            _ =>
            [
                new() { Name = "title", DisplayName = "Title", DataType = ColumnDataType.Text, Required = true, Description = "Primary record title or identifier" },
                new() { Name = "description", DisplayName = "Description", DataType = ColumnDataType.Text, Description = "Key details or summary text" },
                new() { Name = "url", DisplayName = "Source URL", DataType = ColumnDataType.Url, Description = "Reference URL" }
            ]
        };
    }

    public static Dictionary<string, List<ColumnDefinition>> GetAll()
        => Keys.ToDictionary(k => k, Get, StringComparer.OrdinalIgnoreCase);
}
