using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;

namespace DatasetStudio.Application.Processing;

public static partial class DatasetSplitter
{
    private const string MissingStratum = "__missing__";

    public static Dictionary<Guid, DataSplit> Assign(
        IReadOnlyList<ProcessingRecord> records,
        double train,
        double validation,
        double test,
        int seed,
        string? stratifyColumn)
    {
        if (!DomainValidators.AreSplitRatiosValid(train, validation, test))
            throw new ArgumentException("Split ratios must be non-negative and sum to 1.0.", nameof(train));

        var result = new Dictionary<Guid, DataSplit>(records.Count);
        if (records.Count == 0)
            return result;

        var rng = new Random(seed);

        if (string.IsNullOrWhiteSpace(stratifyColumn))
        {
            var ids = records.Select(r => r.Id).ToList();
            Shuffle(ids, rng);
            AssignGroup(ids, train, validation, test, result);
            return result;
        }

        var groups = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var rec in records)
        {
            var raw = GetValueCaseInsensitive(rec.Values, stratifyColumn);
            var key = string.IsNullOrWhiteSpace(raw) ? MissingStratum : raw.Trim().ToLowerInvariant();
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
            }
            list.Add(rec.Id);
        }

        foreach (var key in groups.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var ids = groups[key];
            Shuffle(ids, rng);
            AssignGroup(ids, train, validation, test, result);
        }

        return result;
    }

    private static void AssignGroup(
        List<Guid> ids,
        double trainRatio,
        double validationRatio,
        double testRatio,
        Dictionary<Guid, DataSplit> result)
    {
        var (trainCount, valCount, _) = ComputeCounts(ids.Count, trainRatio, validationRatio, testRatio);

        var idx = 0;
        for (var i = 0; i < trainCount; i++)
            result[ids[idx++]] = DataSplit.Train;
        for (var i = 0; i < valCount; i++)
            result[ids[idx++]] = DataSplit.Validation;
        while (idx < ids.Count)
            result[ids[idx++]] = DataSplit.Test;
    }

    private static (int Train, int Validation, int Test) ComputeCounts(
        int count,
        double trainRatio,
        double validationRatio,
        double testRatio)
    {
        if (count == 0)
            return (0, 0, 0);

        var sum = trainRatio + validationRatio + testRatio;
        var ratios = new[] { trainRatio / sum, validationRatio / sum, testRatio / sum };
        var exact = new[] { count * ratios[0], count * ratios[1], count * ratios[2] };
        var counts = new[] { (int)Math.Floor(exact[0]), (int)Math.Floor(exact[1]), (int)Math.Floor(exact[2]) };

        var remainder = count - (counts[0] + counts[1] + counts[2]);
        if (remainder > 0)
        {
            var order = Enumerable.Range(0, 3)
                .Where(i => ratios[i] > 0)
                .OrderByDescending(i => exact[i] - counts[i])
                .ThenBy(i => i)
                .ToList();

            for (var k = 0; k < remainder; k++)
            {
                counts[order[k % order.Count]]++;
            }
        }

        return (counts[0], counts[1], counts[2]);
    }

    private static void Shuffle<T>(List<T> items, Random rng)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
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
