using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public sealed class ProcessingRecord
{
    public Guid Id { get; set; }
    public Dictionary<string, string?> Values { get; set; } = new(StringComparer.Ordinal);
    public string ContentHash { get; set; } = string.Empty;
}

public static partial class SchemaMapper
{
    public static string NormalizeName(string name) => throw new NotImplementedException("Implemented by Data Processing module.");
    public static Dictionary<string, string> Map(IReadOnlyList<string> headers, IReadOnlyList<ColumnDefinition> columns) => throw new NotImplementedException("Implemented by Data Processing module.");
}

public static partial class ValueCoercer
{
    public static (bool Ok, string? Value) Coerce(string? raw, ColumnDataType type) => throw new NotImplementedException("Implemented by Data Processing module.");
    public static bool IsValid(string? value, ColumnDataType type) => throw new NotImplementedException("Implemented by Data Processing module.");
    public static Dictionary<string, string?> CoerceRecord(IReadOnlyDictionary<string, string?> values, IReadOnlyList<ColumnDefinition> columns) => throw new NotImplementedException("Implemented by Data Processing module.");
}

public sealed class CleaningOutcome
{
    public List<ProcessingRecord> Kept { get; } = [];
    public List<Guid> RemovedIds { get; } = [];
    public HashSet<Guid> ModifiedIds { get; } = [];
    public Dictionary<Guid, Guid> DuplicateOf { get; } = [];
    public List<CleaningPreviewRowDto> Rows { get; } = [];
}

public static partial class CleaningEngine
{
    public static CleaningOutcome Run(
        IReadOnlyList<ProcessingRecord> records,
        IReadOnlyList<CleaningStep> steps,
        IReadOnlyList<ColumnDefinition> columns) => throw new NotImplementedException("Implemented by Data Processing module.");
}

public static partial class DuplicateDetector
{
    public static Dictionary<Guid, Guid> Find(
        IReadOnlyList<ProcessingRecord> records,
        IReadOnlyList<string>? keyColumns,
        bool fuzzy) => throw new NotImplementedException("Implemented by Data Processing module.");
}

public static partial class QualityAnalyzer
{
    public static QualityReportDto Analyze(
        IReadOnlyList<ProcessingRecord> records,
        IReadOnlyList<ColumnDefinition> columns,
        int matrixRows = 100) => throw new NotImplementedException("Implemented by Data Processing module.");
}

public static partial class DatasetSplitter
{
    public static Dictionary<Guid, DataSplit> Assign(
        IReadOnlyList<ProcessingRecord> records,
        double train,
        double validation,
        double test,
        int seed,
        string? stratifyColumn) => throw new NotImplementedException("Implemented by Data Processing module.");
}
