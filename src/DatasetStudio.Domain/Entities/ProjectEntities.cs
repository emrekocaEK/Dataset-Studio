namespace DatasetStudio.Domain.Entities;

public class Project : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Topic { get; set; }
    public Guid OwnerId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool IsArchived { get; set; }
    public Guid? CurrentSchemaId { get; set; }

    public ICollection<DatasetSchema> Schemas { get; set; } = [];
    public ICollection<ResearchJob> ResearchJobs { get; set; } = [];
    public ICollection<Source> Sources { get; set; } = [];
    public ICollection<RawRecord> RawRecords { get; set; } = [];
    public ICollection<DatasetRecord> DatasetRecords { get; set; } = [];
    public ICollection<FilterRun> FilterRuns { get; set; } = [];
    public ICollection<QualityReport> QualityReports { get; set; } = [];
    public ICollection<DatasetVersion> Versions { get; set; } = [];
    public ICollection<DatasetExport> Exports { get; set; } = [];
}

public class DatasetSchema : BaseEntity
{
    public Guid ProjectId { get; set; }
    public int Version { get; set; } = 1;
    public string ColumnsJson { get; set; } = "[]";

    public Project? Project { get; set; }

    public List<ValueObjects.ColumnDefinition> GetColumns()
    {
        if (string.IsNullOrWhiteSpace(ColumnsJson))
            return [];
        return System.Text.Json.JsonSerializer.Deserialize<List<ValueObjects.ColumnDefinition>>(
                   ColumnsJson, ValueObjects.ResearchOptions.JsonOptions) ?? [];
    }

    public void SetColumns(IEnumerable<ValueObjects.ColumnDefinition> columns)
    {
        ColumnsJson = System.Text.Json.JsonSerializer.Serialize(columns.ToList(), ValueObjects.ResearchOptions.JsonOptions);
    }
}
