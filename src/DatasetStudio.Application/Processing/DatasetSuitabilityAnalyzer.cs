using System.Globalization;
using System.Text.Json;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

/// <summary>
/// Deterministic, instant analyzer that evaluates a collected dataset's size, feature variety,
/// completeness, pros/cons, and suitability for classical Machine Learning vs. Deep Learning models.
/// </summary>
public static class DatasetSuitabilityAnalyzer
{
    private static readonly string[] TargetNameHints =
    [
        "target", "label", "class", "diagnosis", "outcome", "status", "churn",
        "fraud", "survived", "default", "sentiment", "category", "disease",
        "result", "y", "price", "salary", "income", "score", "rating",
        "hedef", "etiket", "sinif", "sonuc", "tani", "kategori", "fiyat", "maas", "puan"
    ];

    private static readonly string[] IdNameHints =
    [
        "id", "uuid", "guid", "index", "row_id", "record_id", "unnamed", "url", "link", "href", "slug"
    ];

    private static readonly HashSet<string> OpenLicenses = new(StringComparer.OrdinalIgnoreCase)
    {
        "mit", "cc0", "cc0-1.0", "cc-by-4.0", "cc-by-3.0", "apache-2.0", "bsd", "bsd-3-clause",
        "bsd-2-clause", "odbl", "pddl", "public domain", "unlicense", "isc"
    };

    public static DatasetSuitabilityDto Analyze(
        Source source,
        string? topic,
        IReadOnlyList<ColumnDefinition> columns,
        IReadOnlyList<Dictionary<string, string?>> sampleRows,
        int totalRowCount)
    {
        var rowCount = Math.Max(totalRowCount, sampleRows.Count);
        var effectiveColumns = BuildEffectiveColumns(columns, sampleRows);
        var sampleCount = sampleRows.Count;

        var dto = new DatasetSuitabilityDto
        {
            SourceId = source.Id,
            ProjectId = source.ProjectId,
            Title = ResolveDisplayTitle(source),
            SourceUrl = source.Url,
            Domain = source.Domain,
            Platform = source.DiscoveryMethod,
            Format = source.DocumentKind,
            License = string.IsNullOrWhiteSpace(source.License) ? null : source.License.Trim(),
            RowCount = rowCount,
            ColumnCount = effectiveColumns.Count
        };

        // Analyze per-column stats on sample rows
        var totalCells = (long)sampleCount * Math.Max(1, effectiveColumns.Count);
        long nonEmptyCells = 0;
        var entropySum = 0.0;
        var entropyCols = 0;
        var longTextColCount = 0;
        var highMissingCols = new List<string>();
        var dropCandidates = new List<string>();
        var colStats = new List<ColumnStat>(effectiveColumns.Count);

        foreach (var col in effectiveColumns)
        {
            var nonEmpty = new List<string>(sampleCount);
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in sampleRows)
            {
                if (row.TryGetValue(col.Name, out var v) && !string.IsNullOrWhiteSpace(v))
                {
                    var trimmed = v.Trim();
                    nonEmpty.Add(trimmed);
                    counts[trimmed] = counts.TryGetValue(trimmed, out var c) ? c + 1 : 1;
                }
            }

            nonEmptyCells += nonEmpty.Count;
            var missingRatio = sampleCount > 0 ? 1.0 - ((double)nonEmpty.Count / sampleCount) : 0.0;
            var distinctCount = counts.Count;
            var distinctRatio = nonEmpty.Count > 0 ? (double)distinctCount / nonEmpty.Count : 0.0;
            var avgLen = nonEmpty.Count > 0 ? nonEmpty.Average(x => x.Length) : 0.0;

            var inferredType = col.DataType;
            if (nonEmpty.Count > 0 && inferredType == ColumnDataType.Text)
            {
                inferredType = ColumnTypeInferrer.InferType(nonEmpty.Take(200));
                if (inferredType == ColumnDataType.Text && avgLen < 35 && distinctCount >= 2 && distinctCount <= Math.Min(30, Math.Max(2, nonEmpty.Count / 4)))
                {
                    inferredType = ColumnDataType.Category;
                }
            }

            switch (inferredType)
            {
                case ColumnDataType.Integer:
                case ColumnDataType.Decimal:
                    dto.NumericColumnCount++;
                    break;
                case ColumnDataType.Category:
                    dto.CategoricalColumnCount++;
                    break;
                case ColumnDataType.Boolean:
                    dto.BooleanColumnCount++;
                    break;
                case ColumnDataType.Date:
                    dto.DateColumnCount++;
                    break;
                default:
                    dto.TextColumnCount++;
                    if (avgLen >= 60 && distinctRatio >= 0.4)
                        longTextColCount++;
                    break;
            }

            // Normalized Shannon entropy for diversity
            if (nonEmpty.Count >= 5 && distinctCount >= 2 && distinctCount < nonEmpty.Count)
            {
                var entropy = 0.0;
                foreach (var kv in counts.Values)
                {
                    var p = (double)kv / nonEmpty.Count;
                    entropy -= p * Math.Log2(p);
                }
                var maxEntropy = Math.Log2(distinctCount);
                if (maxEntropy > 0)
                {
                    entropySum += Math.Clamp(entropy / maxEntropy, 0.0, 1.0);
                    entropyCols++;
                }
            }
            else if (distinctCount == nonEmpty.Count && inferredType is ColumnDataType.Integer or ColumnDataType.Decimal && nonEmpty.Count >= 5)
            {
                entropySum += 0.85;
                entropyCols++;
            }

            if (missingRatio >= 0.20)
            {
                highMissingCols.Add($"{col.Name} (%{Math.Round(missingRatio * 100):0})");
            }

            var lowerName = col.Name.Trim().ToLowerInvariant();
            var isLikelyId = IdNameHints.Any(h => lowerName == h || lowerName.EndsWith("_" + h, StringComparison.Ordinal))
                             || inferredType is ColumnDataType.Url or ColumnDataType.Email
                             || (distinctRatio >= 0.98 && nonEmpty.Count >= 30 && inferredType == ColumnDataType.Text && avgLen < 60);
            var isConstant = nonEmpty.Count >= 10 && distinctCount <= 1;

            if (isLikelyId || isConstant)
            {
                dropCandidates.Add(col.Name);
            }

            colStats.Add(new ColumnStat(
                col.Name,
                inferredType,
                nonEmpty.Count,
                missingRatio,
                distinctCount,
                distinctRatio,
                avgLen,
                isLikelyId,
                isConstant,
                counts));
        }

        // Duplicate analysis on sample
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        var sampleDuplicates = 0;
        foreach (var row in sampleRows)
        {
            var hash = RecordData.ComputeContentHash(row);
            if (!seenHashes.Add(hash))
                sampleDuplicates++;
        }

        var dupRatio = sampleCount > 0 ? (double)sampleDuplicates / sampleCount : 0.0;
        dto.DuplicateCount = (int)Math.Round(rowCount * dupRatio);
        dto.DuplicatePercent = Math.Round(dupRatio * 100.0, 1);
        dto.UniqueRowCount = Math.Max(0, rowCount - dto.DuplicateCount);

        dto.CompletenessPercent = totalCells > 0
            ? Math.Round(Math.Clamp((double)nonEmptyCells / totalCells * 100.0, 0.0, 100.0), 1)
            : 0.0;

        // Feature diversity score (mix of column types + normalized entropy + feature count)
        var presentTypeFamilies =
            (dto.NumericColumnCount > 0 ? 1 : 0) +
            (dto.CategoricalColumnCount > 0 ? 1 : 0) +
            (dto.TextColumnCount > 0 ? 1 : 0) +
            (dto.BooleanColumnCount > 0 ? 1 : 0) +
            (dto.DateColumnCount > 0 ? 1 : 0);

        var meanEntropy = entropyCols > 0 ? entropySum / entropyCols : (effectiveColumns.Count > 0 ? 0.5 : 0.0);
        var featureRichness = Math.Min(1.0, effectiveColumns.Count / 15.0);
        var typeMixScore = presentTypeFamilies switch
        {
            >= 3 => 1.0,
            2 => 0.8,
            1 => 0.55,
            _ => 0.2
        };

        dto.DiversityScore = Math.Round(Math.Clamp((meanEntropy * 0.5 + featureRichness * 0.25 + typeMixScore * 0.25) * 100.0, 0.0, 100.0), 1);
        dto.DiversityLabel = dto.DiversityScore >= 75
            ? "Yüksek Çeşitlilik"
            : dto.DiversityScore >= 50
                ? "Orta Çeşitlilik"
                : "Sınırlı Çeşitlilik";

        dto.ScaleTier = rowCount switch
        {
            < 200 => "Çok Küçük (<200)",
            < 1_000 => "Küçük (200–1B)",
            < 10_000 => "Orta (1B–10B)",
            < 100_000 => "Geniş (10B–100B)",
            _ => "Büyük (100B+)"
        };

        dto.HighMissingColumns = highMissingCols.Take(8).ToList();
        dto.DropCandidateColumns = dropCandidates.Take(8).ToList();

        // Infer target column & class balance
        var targetCol = InferTargetColumn(colStats);
        double? minorityClassPercent = null;
        if (targetCol is not null)
        {
            dto.InferredTargetColumn = targetCol.Name;
            if (targetCol.InferredType is ColumnDataType.Category or ColumnDataType.Boolean
                || (targetCol.DistinctCount >= 2 && targetCol.DistinctCount <= 12))
            {
                var ordered = targetCol.ValueCounts.OrderByDescending(kv => kv.Value).ToList();
                var totalTarget = ordered.Sum(kv => kv.Value);
                if (totalTarget > 0 && ordered.Count >= 2)
                {
                    minorityClassPercent = (double)ordered[^1].Value / totalTarget * 100.0;
                    var summaryParts = ordered.Take(4)
                        .Select(kv => $"{kv.Key}: %{(double)kv.Value / totalTarget * 100.0:0.0}");
                    dto.TargetDistributionSummary = string.Join(" · ", summaryParts);
                }
            }
            else if (targetCol.InferredType is ColumnDataType.Integer or ColumnDataType.Decimal)
            {
                dto.TargetDistributionSummary = $"Sürekli sayısal hedef ({targetCol.DistinctCount:N0} farklı değer)";
            }
        }

        // Determine ML vs. Deep Learning suitability & applicable tasks
        var isNlpCorpus = longTextColCount >= 1 && rowCount >= 300;
        var isRichTabular = (dto.NumericColumnCount + dto.CategoricalColumnCount + dto.BooleanColumnCount) >= 2;

        if (isNlpCorpus)
        {
            dto.PrimaryParadigm = "DeepLearning";
            dto.PrimaryParadigmTitle = "Derin Öğrenme (DL / NLP)";
            dto.ParadigmExplanation =
                $"Veri setinde serbest metin/uzun içerik sütunu ({longTextColCount} adet) ve {rowCount:N0} kayıt bulunuyor. Doğal dil örüntülerini yakalamak için Transformer tabanlı Derin Öğrenme modelleri (BERT, RoBERTa) klasik yöntemlerden belirgin biçimde daha iyi sonuç verir; hızlı referans model (baseline) olarak TF-IDF + LinearSVC kurulabilir.";
            dto.RecommendedModels = ["BERT / RoBERTa Fine-Tuning", "DistilBERT", "TF-IDF + LinearSVC (baseline)", "BiLSTM"];
            dto.ApplicableTasks = InferNlpTasks(targetCol);
        }
        else if (rowCount >= 25_000 && isRichTabular)
        {
            dto.PrimaryParadigm = "HybridMlAndDl";
            dto.PrimaryParadigmTitle = "Makine Öğrenmesi & Derin Öğrenme (ML + DL)";
            dto.ParadigmExplanation =
                $"{rowCount:N0} satır ve {dto.ColumnCount} özellik ile hem güçlü Gradient Boosting (ML) hem de tablo verisine özel Derin Öğrenme (DL) mimarilerini eğitmek için yeterli ölçek mevcut. Pratikte LightGBM/CatBoost ile çok hızlı yüksek doğruluk elde edilip FT-Transformer veya TabNet ile kıyaslanabilir.";
            dto.RecommendedModels = ["LightGBM", "CatBoost", "XGBoost", "FT-Transformer", "TabNet", "PyTorch MLP"];
            dto.ApplicableTasks = InferTabularTasks(targetCol, isRichTabular);
        }
        else if (rowCount >= 5_000 && isRichTabular)
        {
            dto.PrimaryParadigm = "HybridMlAndDl";
            dto.PrimaryParadigmTitle = "Öncelikli ML + Opsiyonel DL (ML & Tablo DL)";
            dto.ParadigmExplanation =
                $"{rowCount:N0} kayıt orta-geniş ölçektedir. Öncelikle Makine Öğrenmesi modelleri (LightGBM, XGBoost, CatBoost) genellikle daha yüksek genelleme ve daha düşük aşırı öğrenme (overfitting) riski sunar; ancak düzenlileştirme (dropout, early stopping) ile hafif bir PyTorch MLP veya TabNet de denenebilir.";
            dto.RecommendedModels = ["LightGBM", "XGBoost", "CatBoost", "Random Forest", "PyTorch MLP (düzenlileştirilmiş)"];
            dto.ApplicableTasks = InferTabularTasks(targetCol, isRichTabular);
        }
        else
        {
            dto.PrimaryParadigm = "MachineLearning";
            dto.PrimaryParadigmTitle = "Klasik Makine Öğrenmesi (ML)";
            dto.ParadigmExplanation = rowCount < 1_000
                ? $"Veri seti {rowCount:N0} kayıt ile küçük ölçeklidir. Derin Öğrenme (sinir ağları) bu boyutta hızla ezberleme (overfitting) yapar. Çapraz doğrulama (k-fold CV) ile klasik Makine Öğrenmesi modelleri (Random Forest, XGBoost, Logistic Regression, SVM) açık ara daha güvenilir sonuç verir."
                : $"Veri seti {rowCount:N0} kayıt ile tablo yapısındadır. 5.000 kaydın altındaki yapısal verilerde Gradient Boosting ve klasik ML algoritmaları (XGBoost, LightGBM, CatBoost, Random Forest) Derin Öğrenme modellerine kıyasla hem daha doğru hem daha yorumlanabilir sonuç üretir.";
            dto.RecommendedModels = rowCount < 300
                ? ["Logistic Regression / Ridge", "Random Forest", "SVM", "k-NN (çapraz doğrulama ile)"]
                : ["XGBoost", "LightGBM", "CatBoost", "Random Forest", "Logistic Regression / SVM"];
            dto.ApplicableTasks = InferTabularTasks(targetCol, isRichTabular);
        }

        // Overall suitability score (0 - 100)
        var sizeScore = rowCount switch
        {
            >= 50_000 => 100.0,
            >= 10_000 => 92.0,
            >= 2_000 => 82.0,
            >= 500 => 70.0,
            >= 100 => 52.0,
            _ => 28.0
        };
        var completenessScore = dto.CompletenessPercent;
        var uniquenessScore = Math.Max(0.0, 100.0 - dto.DuplicatePercent);
        var platformTrustScore = source.DiscoveryMethod switch
        {
            DiscoveryMethod.HuggingFace or DiscoveryMethod.Uci or DiscoveryMethod.Zenodo or DiscoveryMethod.Kaggle => 95.0,
            DiscoveryMethod.GitHub => 85.0,
            _ => 70.0
        };

        dto.SuitabilityScore = Math.Round(Math.Clamp(
            sizeScore * 0.30 +
            completenessScore * 0.25 +
            dto.DiversityScore * 0.20 +
            uniquenessScore * 0.15 +
            platformTrustScore * 0.10, 0.0, 100.0), 1);

        dto.SuitabilityTier = dto.SuitabilityScore >= 80
            ? "Çok Uygun"
            : dto.SuitabilityScore >= 60
                ? "Uygun"
                : "Kısıtlı / Ön İşleme Gerekli";

        // Build concrete, evidence-based Pros
        BuildPros(dto, source, rowCount, targetCol, isNlpCorpus);

        // Build honest, actionable Cons
        BuildCons(dto, source, rowCount, minorityClassPercent, colStats, isNlpCorpus);

        // Build concise "Why Choose" verdict
        var topicClause = !string.IsNullOrWhiteSpace(topic) ? $"\"{topic.Trim()}\" konusu için " : string.Empty;
        var paradigmShort = dto.PrimaryParadigm switch
        {
            "DeepLearning" => "Derin Öğrenme / NLP",
            "HybridMlAndDl" => "hem ML hem Tablo DL",
            _ => "klasik Makine Öğrenmesi (ML)"
        };
        dto.WhyChoose =
            $"{topicClause}{dto.RowCount:N0} doğrulanmış kayıt, {dto.ColumnCount} sütun ve %{dto.CompletenessPercent:0.0} veri doluluk oranı ile {dto.SuitabilityTier.ToLower(CultureInfo.GetCultureInfo("tr-TR"))} bir kaynaktır ({dto.SuitabilityScore:0.0}/100). Özellikle {paradigmShort} eğitimleri ve {dto.ApplicableTasks.FirstOrDefault() ?? "keşifsel veri analizi"} çalışmalarında tercih edilmelidir.";

        return dto;
    }

    public static DatasetSuitabilityDto? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Trim() == "{}")
            return null;
        try
        {
            var dto = JsonSerializer.Deserialize<DatasetSuitabilityDto>(json, ResearchOptions.JsonOptions);
            return dto is not null && dto.RowCount > 0 ? dto : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(DatasetSuitabilityDto dto)
        => JsonSerializer.Serialize(dto, ResearchOptions.JsonOptions);

    private static void BuildPros(
        DatasetSuitabilityDto dto,
        Source source,
        int rowCount,
        ColumnStat? targetCol,
        bool isNlpCorpus)
    {
        if (rowCount >= 10_000)
            dto.Pros.Add($"{rowCount:N0} doğrulanmış kayıt ile güçlü istatistiksel güvenilirlik ve düşük varyanslı model eğitimi sağlar.");
        else if (rowCount >= 1_000)
            dto.Pros.Add($"{rowCount:N0} kayıt ile çapraz doğrulama ve özellik mühendisliği için dengeli bir örneklem sunar.");
        else
            dto.Pros.Add($"Hızlı prototipleme ve temel algoritma karşılaştırmaları için hafif ve kolay işlenebilir boyuttadır ({rowCount:N0} satır).");

        if (dto.CompletenessPercent >= 95.0)
            dto.Pros.Add($"Çok yüksek veri doluluk oranı (%{dto.CompletenessPercent:0.0}); minimum eksik değer doldurma (imputation) gerektirir.");
        else if (dto.CompletenessPercent >= 85.0)
            dto.Pros.Add($"İyi veri doluluk oranı (%{dto.CompletenessPercent:0.0}); çoğu sütun doğrudan eğitim için kullanılabilir.");

        if (dto.DiversityScore >= 70.0)
            dto.Pros.Add($"Yüksek özellik çeşitliliği ({dto.DiversityScore:0.0}/100): {BuildTypeBreakdownText(dto)}.");
        else if (dto.ColumnCount >= 5)
            dto.Pros.Add($"{dto.ColumnCount} farklı özellik sütunu içerir ({BuildTypeBreakdownText(dto)}).");

        if (dto.DuplicatePercent <= 1.0 && rowCount > 0)
            dto.Pros.Add($"Tekrarlanan kayıt oranı çok düşük (%{dto.DuplicatePercent:0.0}); veri sızıntısı (data leakage) riski azdır.");

        if (targetCol is not null)
            dto.Pros.Add($"Doğrudan kullanılabilecek olası hedef değişken tespit edildi: '{targetCol.Name}'.");

        if (isNlpCorpus)
            dto.Pros.Add("Uzun metin içeriği sayesinde Transformer/LLM ince ayar (fine-tuning) ve embedding görevlerine uygundur.");

        if (!string.IsNullOrWhiteSpace(dto.License) && OpenLicenses.Contains(dto.License))
            dto.Pros.Add($"Açık ve net lisans bilgisi mevcut ({dto.License}); araştırma ve model geliştirmede rahatça kullanılabilir.");

        if (source.DiscoveryMethod is DiscoveryMethod.HuggingFace or DiscoveryMethod.Uci or DiscoveryMethod.Zenodo or DiscoveryMethod.Kaggle)
            dto.Pros.Add($"Güvenilir açık veri platformundan ({source.DiscoveryMethod}) doğrudan orijinal veri dosyası olarak indirildi.");
    }

    private static void BuildCons(
        DatasetSuitabilityDto dto,
        Source source,
        int rowCount,
        double? minorityClassPercent,
        List<ColumnStat> colStats,
        bool isNlpCorpus)
    {
        if (rowCount < 500)
            dto.Cons.Add($"Küçük örneklem ({rowCount:N0} kayıt): Derin öğrenme (DL) için yetersizdir, yüksek overfitting riski taşır. Python'da k-fold çapraz doğrulama önerilir.");
        else if (rowCount < 5_000 && !isNlpCorpus)
            dto.Cons.Add($"Orta-küçük ölçek ({rowCount:N0} kayıt): Karmaşık derin sinir ağları yerine Gradient Boosting / klasik ML tercih edilmelidir.");

        if (dto.CompletenessPercent < 85.0)
            dto.Cons.Add($"Eksik değer oranı dikkat gerektiriyor (%{(100.0 - dto.CompletenessPercent):0.0} boş hücre). Python'da imputation veya sütun eleme yapılmalı.");

        if (dto.HighMissingColumns.Count > 0)
            dto.Cons.Add($"Yüksek eksik değerli sütunlar var: {string.Join(", ", dto.HighMissingColumns.Take(4))}.");

        if (dto.DuplicatePercent >= 5.0)
            dto.Cons.Add($"Yüksek tekrarlı kayıt oranı (%{dto.DuplicatePercent:0.0} / ~{dto.DuplicateCount:N0} satır). Train/test ayrımından önce deduplikasyon yapılmalıdır.");

        if (minorityClassPercent.HasValue && minorityClassPercent.Value < 20.0)
            dto.Cons.Add($"Hedef sınıflarda dengesizlik mevcut (en küçük sınıf %{minorityClassPercent.Value:0.0}). Class weight, SMOTE veya F1/AUC metriği kullanılmalı.");

        if (dto.DropCandidateColumns.Count > 0)
            dto.Cons.Add($"Kimlik/URL veya sabit değerli sütunlar içeriyor ({string.Join(", ", dto.DropCandidateColumns.Take(4))}); eğitim öncesi çıkarılmalıdır.");

        if (string.IsNullOrWhiteSpace(dto.License))
            dto.Cons.Add("Lisans bilgisi kaynak metadata'sında belirtilmemiş; ticari kullanım öncesi orijinal sayfadan kontrol edilmeli.");

        if (colStats.Count(c => c.InferredType == ColumnDataType.Text && !c.IsLikelyId) == 0 && dto.ColumnCount <= 3)
            dto.Cons.Add($"Az sayıda özellik ({dto.ColumnCount} sütun) içerdiğinden modelin ayırt edici gücü sınırlı kalabilir.");

        if (source.MalformedRowCount > 0)
            dto.Cons.Add($"Ayrıştırma sırasında {source.MalformedRowCount:N0} bozuk satır otomatik elendi.");

        if (dto.Cons.Count == 0)
            dto.Cons.Add("Belirgin bir yapısal risk tespit edilmedi; yine de Python'da aykırı değer (outlier) ve dağılım kontrolü yapılması önerilir.");
    }

    private static string BuildTypeBreakdownText(DatasetSuitabilityDto dto)
    {
        var parts = new List<string>();
        if (dto.NumericColumnCount > 0) parts.Add($"{dto.NumericColumnCount} sayısal");
        if (dto.CategoricalColumnCount > 0) parts.Add($"{dto.CategoricalColumnCount} kategorik");
        if (dto.TextColumnCount > 0) parts.Add($"{dto.TextColumnCount} metin");
        if (dto.BooleanColumnCount > 0) parts.Add($"{dto.BooleanColumnCount} mantıksal");
        if (dto.DateColumnCount > 0) parts.Add($"{dto.DateColumnCount} tarih");
        return parts.Count > 0 ? string.Join(", ", parts) : "genel metin";
    }

    private static List<ColumnDefinition> BuildEffectiveColumns(
        IReadOnlyList<ColumnDefinition> columns,
        IReadOnlyList<Dictionary<string, string?>> sampleRows)
    {
        if (columns.Count > 0)
            return columns.ToList();

        var keys = sampleRows
            .SelectMany(r => r.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToList();

        return keys.Select(k => new ColumnDefinition
        {
            Name = k,
            DisplayName = ColumnNameSanitizer.ToDisplayName(k, k),
            DataType = ColumnTypeInferrer.InferType(sampleRows.Take(100).Select(r => r.TryGetValue(k, out var v) ? v : null))
        }).ToList();
    }

    private static ColumnStat? InferTargetColumn(List<ColumnStat> stats)
    {
        if (stats.Count == 0)
            return null;

        // 1. Exact or suffix name hint (excluding likely IDs)
        var byHint = stats.FirstOrDefault(s =>
        {
            if (s.IsLikelyId || s.IsConstant) return false;
            var lower = s.Name.Trim().ToLowerInvariant();
            return TargetNameHints.Any(h => lower == h || lower.EndsWith("_" + h, StringComparison.Ordinal));
        });
        if (byHint is not null)
            return byHint;

        // 2. Last non-ID low-cardinality categorical/boolean column
        var lastCat = stats.LastOrDefault(s =>
            !s.IsLikelyId && !s.IsConstant &&
            s.DistinctCount >= 2 && s.DistinctCount <= 12 &&
            s.InferredType is ColumnDataType.Category or ColumnDataType.Boolean or ColumnDataType.Integer or ColumnDataType.Text);
        if (lastCat is not null)
            return lastCat;

        return null;
    }

    private static List<string> InferTabularTasks(ColumnStat? targetCol, bool isRichTabular)
    {
        var tasks = new List<string>();
        if (targetCol is not null)
        {
            if (targetCol.DistinctCount == 2)
                tasks.Add("İkili Sınıflandırma (Binary Classification)");
            else if (targetCol.DistinctCount is >= 3 and <= 15 &&
                     targetCol.InferredType is ColumnDataType.Category or ColumnDataType.Boolean or ColumnDataType.Text or ColumnDataType.Integer)
                tasks.Add("Çok Sınıflı Sınıflandırma (Multi-Class Classification)");
            else if (targetCol.InferredType is ColumnDataType.Integer or ColumnDataType.Decimal)
                tasks.Add("Regresyon (Regression / Tahminleme)");
        }

        if (isRichTabular)
        {
            tasks.Add("Özellik Önem Analizi (Feature Importance / SHAP)");
            tasks.Add("Kümeleme ve Anomali Tespiti (Clustering / Anomaly Detection)");
        }

        if (tasks.Count == 0)
            tasks.Add("Keşifsel Veri Analizi (EDA)");

        return tasks.Distinct().ToList();
    }

    private static List<string> InferNlpTasks(ColumnStat? targetCol)
    {
        var tasks = new List<string>();
        if (targetCol is not null && targetCol.DistinctCount >= 2 && targetCol.DistinctCount <= 20)
            tasks.Add("Metin Sınıflandırma / Duygu Analizi (Text Classification)");
        tasks.Add("Anlamsal Arama & Embedding Üretimi");
        tasks.Add("Konu Modelleme / Kümeleme (Topic Modeling)");
        return tasks;
    }

    private static string ResolveDisplayTitle(Source source)
    {
        if (!string.IsNullOrWhiteSpace(source.Title))
            return source.Title.Trim();
        if (!string.IsNullOrWhiteSpace(source.OriginalFileName))
            return Path.GetFileNameWithoutExtension(source.OriginalFileName);
        if (Uri.TryCreate(source.Url, UriKind.Absolute, out var uri))
        {
            var last = uri.Segments.LastOrDefault()?.Trim('/');
            if (!string.IsNullOrWhiteSpace(last))
                return Uri.UnescapeDataString(last);
        }
        return source.Domain;
    }

    private sealed record ColumnStat(
        string Name,
        ColumnDataType InferredType,
        int NonEmptyCount,
        double MissingRatio,
        int DistinctCount,
        double DistinctRatio,
        double AvgLength,
        bool IsLikelyId,
        bool IsConstant,
        Dictionary<string, int> ValueCounts);
}
