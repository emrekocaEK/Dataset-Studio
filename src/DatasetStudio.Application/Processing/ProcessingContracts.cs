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
}

public static partial class ValueCoercer
{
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
}

public static partial class DuplicateDetector
{
}

public static partial class QualityAnalyzer
{
}

public static partial class DatasetSplitter
{
}
