using System.Globalization;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public static partial class QualityAnalyzer
{
    public static QualityReportDto Analyze(
        IReadOnlyList<ProcessingRecord> records,
        IReadOnlyList<ColumnDefinition> columns,
        int matrixRows = 100)
    {
        var report = new QualityReportDto
        {
            CreatedAt = DateTimeOffset.UtcNow,
            RecordCount = records.Count
        };

        var duplicates = DuplicateDetector.Find(records, keyColumns: null, fuzzy: false);
        report.DuplicateCount = duplicates.Count;
        report.DuplicatePercent = records.Count == 0
            ? 0
            : (double)duplicates.Count / records.Count * 100.0;

        var totalOutliers = 0;

        foreach (var col in columns)
        {
            var colReport = AnalyzeColumn(records, col);
            totalOutliers += colReport.OutlierCount;
            report.Columns.Add(colReport);
        }

        if (records.Count == 0 || columns.Count == 0)
        {
            report.CompletenessScore = 0;
            report.ValidityScore = 0;
            report.UniquenessScore = 0;
            report.OutlierPenalty = 0;
            report.OverallScore = 0;
        }
        else
        {
            report.CompletenessScore = report.Columns.Average(c => c.CompletenessPercent);
            report.ValidityScore = report.Columns.Average(c => c.TypeValidityPercent);
            report.UniquenessScore = 100.0 - report.DuplicatePercent;

            var totalCells = (double)records.Count * columns.Count;
            var outlierRate = totalCells > 0 ? Math.Clamp(totalOutliers / totalCells * 100.0, 0.0, 100.0) : 0.0;
            report.OutlierPenalty = Math.Clamp(100.0 - outlierRate, 0.0, 100.0);

            report.OverallScore = Math.Clamp(
                0.4 * report.CompletenessScore +
                0.3 * report.ValidityScore +
                0.2 * report.UniquenessScore +
                0.1 * report.OutlierPenalty,
                0.0,
                100.0);
        }

        var takeRows = Math.Min(Math.Max(0, matrixRows), records.Count);
        for (var i = 0; i < takeRows; i++)
        {
            var rec = records[i];
            var rowMask = new List<bool>(columns.Count);
            foreach (var col in columns)
            {
                var raw = GetValueCaseInsensitive(rec.Values, col.Name);
                rowMask.Add(string.IsNullOrWhiteSpace(raw));
            }
            report.MissingMatrix.Add(rowMask);
        }

        return report;
    }

    private static ColumnQualityDto AnalyzeColumn(IReadOnlyList<ProcessingRecord> records, ColumnDefinition col)
    {
        var dto = new ColumnQualityDto
        {
            Name = col.Name,
            DisplayName = string.IsNullOrWhiteSpace(col.DisplayName) ? col.Name : col.DisplayName,
            DataType = col.DataType,
            TotalCount = records.Count
        };

        if (records.Count == 0)
            return dto;

        var missingCount = 0;
        var validCount = 0;
        var nonMissing = new List<string>(records.Count);
        var freq = new Dictionary<string, (string Original, int Count)>(StringComparer.OrdinalIgnoreCase);
        var nums = new List<double>();
        var lengths = new List<int>();

        var isNumeric = col.DataType is ColumnDataType.Integer or ColumnDataType.Decimal;
        var isTextLike = col.DataType is ColumnDataType.Text or ColumnDataType.Category or ColumnDataType.Url or ColumnDataType.Email;

        foreach (var rec in records)
        {
            var raw = GetValueCaseInsensitive(rec.Values, col.Name);
            if (string.IsNullOrWhiteSpace(raw))
            {
                missingCount++;
                continue;
            }

            var trimmed = raw.Trim();
            nonMissing.Add(trimmed);

            if (freq.TryGetValue(trimmed, out var existing))
                freq[trimmed] = (existing.Original, existing.Count + 1);
            else
                freq[trimmed] = (trimmed, 1);

            var (ok, coerced) = ValueCoercer.Coerce(trimmed, col.DataType);
            if (ok)
            {
                validCount++;
                if (isNumeric && coerced is not null &&
                    double.TryParse(coerced, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    nums.Add(num);
                }
            }

            if (isTextLike)
                lengths.Add(trimmed.Length);
        }

        dto.MissingCount = missingCount;
        dto.MissingPercent = (double)missingCount / records.Count * 100.0;
        dto.CompletenessPercent = 100.0 - dto.MissingPercent;
        dto.DistinctCount = freq.Count;
        dto.TypeValidityPercent = nonMissing.Count == 0
            ? 100.0
            : (double)validCount / nonMissing.Count * 100.0;

        if (isNumeric && nums.Count > 0)
        {
            nums.Sort();
            dto.Min = nums[0];
            dto.Max = nums[^1];
            dto.Mean = nums.Average();
            dto.Median = Percentile(nums, 0.5);

            if (nums.Count >= 4)
            {
                var q1 = Percentile(nums, 0.25);
                var q3 = Percentile(nums, 0.75);
                var iqr = q3 - q1;
                var lower = q1 - 1.5 * iqr;
                var upper = q3 + 1.5 * iqr;
                dto.OutlierCount = nums.Count(x => x < lower || x > upper);
            }
        }

        if (isTextLike && lengths.Count > 0)
        {
            dto.MinLength = lengths.Min();
            dto.MaxLength = lengths.Max();
            dto.AvgLength = lengths.Average();
        }

        dto.TopValues = freq.Values
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Original, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(v => new TopValueDto(v.Original, v.Count))
            .ToList();

        return dto;
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 1)
            return sorted[0];

        var pos = p * (sorted.Count - 1);
        var lower = (int)Math.Floor(pos);
        var upper = (int)Math.Ceiling(pos);
        if (lower == upper)
            return sorted[lower];

        var frac = pos - lower;
        return sorted[lower] + (sorted[upper] - sorted[lower]) * frac;
    }

    private static string? GetValueCaseInsensitive(IDictionary<string, string?> values, string key)
    {
        if (values.TryGetValue(key, out var exact))
            return exact;
        foreach (var kv in values)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }
}
