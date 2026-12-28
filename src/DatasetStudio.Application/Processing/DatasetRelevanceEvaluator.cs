using System.Globalization;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public static class DatasetRelevanceEvaluator
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "data", "dataset", "datasets", "csv", "json", "parquet",
        "veri", "verisi", "verileri", "verilerinin", "seti", "setleri", "toplama", "toplanması",
        "toplanmasi", "araştırma", "arastirma", "about", "using", "into", "that", "this", "based"
    };

    private static readonly HashSet<string> ImageOnlyTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "modality:image", "image-classification", "object-detection", "image-segmentation", "computer-vision"
    };

    public static DatasetCandidateInfo Evaluate(
        DatasetCandidateInfo candidate,
        string topic,
        IReadOnlyList<string> expandedQueries,
        IReadOnlyList<ColumnDefinition>? requestedColumns)
    {
        var reqCols = (requestedColumns ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .ToList();

        var topicTokens = ExtractTokens(topic);
        foreach (var q in expandedQueries)
        {
            foreach (var tok in ExtractTokens(q))
                topicTokens.Add(tok);
        }

        // 1. Topic / README / Tags match (0.35)
        var titleText = candidate.Title.ToLowerInvariant();
        var descText = (candidate.Description ?? string.Empty).ToLowerInvariant();
        var tagsText = string.Join(' ', candidate.Tags).ToLowerInvariant();
        var idText = candidate.ExternalId.ToLowerInvariant();

        double titleHits = 0;
        double bodyHits = 0;
        var matchedTerms = new List<string>();
        foreach (var tok in topicTokens)
        {
            var inTitle = titleText.Contains(tok, StringComparison.Ordinal) || idText.Contains(tok, StringComparison.Ordinal);
            var inBody = descText.Contains(tok, StringComparison.Ordinal) || tagsText.Contains(tok, StringComparison.Ordinal);
            if (inTitle)
            {
                titleHits += 1.0;
                if (matchedTerms.Count < 4) matchedTerms.Add(tok);
            }
            else if (inBody)
            {
                bodyHits += 0.65;
                if (matchedTerms.Count < 4) matchedTerms.Add(tok);
            }
        }

        var topicDenom = Math.Max(1.0, Math.Min(topicTokens.Count, 3));
        var topicScore = topicTokens.Count == 0
            ? 0.5
            : Math.Min(1.0, (titleHits + bodyHits * 0.7) / topicDenom);

        // Hard penalty if ZERO topic token matches anywhere
        var zeroTopicMatch = topicTokens.Count > 0 && titleHits == 0 && bodyHits == 0;

        // 2. Column overlap & schema richness (0.25)
        var matchedCols = new List<string>();
        double columnScore;
        if (reqCols.Count > 0)
        {
            if (candidate.Columns.Count > 0)
            {
                var candidateHeaders = candidate.Columns
                    .SelectMany(c => new[] { c.Name, c.DisplayName })
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var map = SchemaMapper.Map(candidateHeaders, reqCols);
                matchedCols = map.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                columnScore = (double)matchedCols.Count / reqCols.Count;
            }
            else
            {
                // Partial credit if column names appear in README
                foreach (var rc in reqCols)
                {
                    if (descText.Contains(rc.Name.ToLowerInvariant(), StringComparison.Ordinal) ||
                        (!string.IsNullOrWhiteSpace(rc.DisplayName) && descText.Contains(rc.DisplayName.ToLowerInvariant(), StringComparison.Ordinal)))
                    {
                        matchedCols.Add(rc.Name);
                    }
                }
                columnScore = (double)matchedCols.Count / reqCols.Count * 0.5;
            }
        }
        else
        {
            columnScore = candidate.Columns.Count switch
            {
                >= 5 => 1.0,
                >= 2 => 0.85,
                1 => 0.5,
                _ => 0.35
            };
        }

        // 3. Modality & task alignment (0.20)
        var isImageOnly = candidate.Modality == DatasetModality.Image ||
                          (candidate.Tags.Any(t => ImageOnlyTags.Contains(t)) && candidate.Modality != DatasetModality.Tabular && candidate.Columns.Count <= 2);

        double modalityScore;
        if (candidate.Modality == DatasetModality.Tabular)
            modalityScore = 1.0;
        else if (candidate.Modality == DatasetModality.Multimodal)
            modalityScore = 0.85;
        else if (candidate.Modality == DatasetModality.Text)
            modalityScore = reqCols.Count >= 3 ? 0.55 : 0.80;
        else if (isImageOnly)
            modalityScore = reqCols.Count > 0 ? 0.20 : 0.45;
        else
            modalityScore = 0.50;

        // 4. File quality, row count & reliability (0.20)
        double qualityScore = 0.0;
        if (candidate.Files.Count > 0) qualityScore += 0.45;
        if (candidate.PrimaryFormat is DocumentKind.Parquet or DocumentKind.Csv or DocumentKind.Jsonl or DocumentKind.Xlsx) qualityScore += 0.20;
        if (candidate.EstimatedRowCount is >= 100) qualityScore += 0.15;
        else if (candidate.EstimatedRowCount is > 0) qualityScore += 0.08;
        if (!string.IsNullOrWhiteSpace(candidate.License)) qualityScore += 0.10;
        qualityScore += Math.Min(0.10, candidate.PopularityHint * 0.10);

        var total = (topicScore * 0.35) + (columnScore * 0.25) + (modalityScore * 0.20) + (qualityScore * 0.20);
        if (zeroTopicMatch)
            total = Math.Min(total, 0.25);
        if (candidate.Files.Count == 0)
            total = Math.Min(total, 0.30);
        if (isImageOnly && reqCols.Count >= 2 && matchedCols.Count == 0)
            total = Math.Min(total, 0.35);

        total = Math.Round(Math.Clamp(total, 0.0, 1.0), 3);

        var relevance = (candidate.Files.Count == 0 || zeroTopicMatch || total < 0.40)
            ? DatasetRelevance.Irrelevant
            : total >= 0.70
                ? DatasetRelevance.HighMatch
                : DatasetRelevance.PartialMatch;

        var reasonParts = new List<string>();
        if (matchedTerms.Count > 0)
            reasonParts.Add($"Konu: {string.Join(", ", matchedTerms)}");
        else if (zeroTopicMatch)
            reasonParts.Add("Konu terimleri eşleşmedi");

        if (matchedCols.Count > 0)
            reasonParts.Add($"Kolonlar: {string.Join(", ", matchedCols.Take(5))}");
        else if (candidate.Columns.Count > 0)
            reasonParts.Add($"{candidate.Columns.Count} kolon");

        if (candidate.EstimatedRowCount is > 0)
            reasonParts.Add($"{candidate.EstimatedRowCount.Value:N0} kayıt");

        if (candidate.Files.Count == 0)
            reasonParts.Add("İndirilebilir veri dosyası bulunamadı");

        if (isImageOnly)
            reasonParts.Add("Görüntü ağırlıklı");

        var reason = string.Join(" • ", reasonParts);

        return candidate with
        {
            Relevance = relevance,
            RelevanceScore = total,
            RelevanceReason = reason
        };
    }

    private static HashSet<string> ExtractTokens(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return set;

        var lower = text.ToLower(CultureInfo.GetCultureInfo("tr-TR"));
        var parts = lower.Split([' ', ',', ';', ':', '-', '_', '/', '(', ')', '[', ']', '.', '?', '!'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var p in parts)
        {
            if (p.Length >= 3 && !StopWords.Contains(p))
                set.Add(p);
        }

        return set;
    }
}
