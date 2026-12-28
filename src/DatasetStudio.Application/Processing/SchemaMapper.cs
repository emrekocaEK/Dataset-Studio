using System.Globalization;
using System.Text;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Application.Processing;

public static partial class SchemaMapper
{
    private static readonly string[][] SynonymGroups =
    [
        ["title", "baslik", "name", "ad", "isim", "adi", "heading", "header", "label", "urunadi", "productname"],
        ["price", "fiyat", "tutar", "cost", "ucret", "amount", "bedel", "fiyati"],
        ["url", "link", "adres", "source", "website", "web", "site", "href", "uri", "kaynak"],
        ["date", "tarih", "datetime", "createdat", "publishedat", "gun", "zaman"],
        ["email", "eposta", "mail", "emailaddress", "epostaadresi"],
        ["description", "aciklama", "ozet", "summary", "desc", "details", "detay", "tanim"],
        ["category", "kategori", "type", "tur", "tip", "group", "grup", "sinif", "cat"],
        ["phone", "telefon", "tel", "gsm", "mobile", "cep", "phonenumber", "telefonnumarasi"],
        ["company", "sirket", "firma", "organization", "org", "kurum", "brand", "marka", "vendor", "satici"],
        ["content", "icerik", "metin", "body", "text", "article", "makale", "yazi", "message", "mesaj"],
        ["id", "identifier", "code", "kod", "sku", "numara"],
        ["location", "konum", "city", "sehir", "il", "district", "ilce", "country", "ulke"],
        ["rating", "puan", "score", "skor", "stars", "yildiz"],
        ["quantity", "adet", "miktar", "count", "sayi", "qty", "stock", "stok"],
        ["status", "durum", "state"],
        ["author", "yazar", "creator", "owner", "sahip"],
        ["image", "resim", "gorsel", "photo", "foto", "thumbnail", "img"],
        ["age", "yas", "patientage", "hasta_yasi", "hastayasi"],
        ["gender", "sex", "cinsiyet"],
        ["diagnosis", "tani", "teshis", "target", "class", "outcome", "sonuc", "etiket", "hastalık", "hastalik", "disease"],
        ["income", "gelir", "salary", "maas", "wage", "earning", "kazanc"],
        ["weight", "agirlik", "kilo", "mass"],
        ["height", "boy", "length", "uzunluk"],
        ["bmi", "vki", "bodymassindex"],
        ["education", "egitim", "ogrenim"],
        ["occupation", "meslek", "job", "work"],
        ["zip", "zipcode", "postal", "postakodu"],
        ["percent", "percentage", "oran", "yuzde", "rate"]
    ];

    private static readonly Dictionary<string, int> SynonymIndex = BuildSynonymIndex();

    private static Dictionary<string, int> BuildSynonymIndex()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < SynonymGroups.Length; i++)
        {
            foreach (var token in SynonymGroups[i])
            {
                map[token] = i;
            }
        }
        return map;
    }

    public static string NormalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        var folded = FoldTurkish(name).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            var lower = char.ToLowerInvariant(ch);
            if ((lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9'))
            {
                sb.Append(lower);
            }
            else if (char.IsLetterOrDigit(lower))
            {
                sb.Append(lower);
            }
        }
        return sb.ToString();
    }

    public static Dictionary<string, string> Map(
        IReadOnlyList<string> headers,
        IReadOnlyList<ColumnDefinition> columns)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (headers.Count == 0 || columns.Count == 0)
            return result;

        var colInfos = columns
            .Select(c => new ColumnCandidate(
                c.Name,
                NormalizeName(c.Name),
                NormalizeName(c.DisplayName)))
            .ToList();

        var uniqueHeaders = new List<HeaderCandidate>(headers.Count);
        var seenHeaders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in headers)
        {
            if (h is null || !seenHeaders.Add(h))
                continue;
            var norm = NormalizeName(h);
            if (norm.Length == 0)
                continue;
            uniqueHeaders.Add(new HeaderCandidate(h, norm));
        }

        var usedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: exact normalized match against column Name or DisplayName
        foreach (var hc in uniqueHeaders)
        {
            if (result.ContainsKey(hc.Raw))
                continue;

            var match = colInfos.FirstOrDefault(c =>
                !usedColumns.Contains(c.Name) &&
                (string.Equals(hc.Normalized, c.NormalizedName, StringComparison.Ordinal) ||
                 (c.NormalizedDisplayName.Length > 0 && string.Equals(hc.Normalized, c.NormalizedDisplayName, StringComparison.Ordinal))));

            if (match is not null)
            {
                result[hc.Raw] = match.Name;
                usedColumns.Add(match.Name);
            }
        }

        // Pass 2: synonym group match
        foreach (var hc in uniqueHeaders)
        {
            if (result.ContainsKey(hc.Raw))
                continue;
            if (!SynonymIndex.TryGetValue(hc.Normalized, out var headerGroup))
                continue;

            var match = colInfos.FirstOrDefault(c =>
                !usedColumns.Contains(c.Name) &&
                ((SynonymIndex.TryGetValue(c.NormalizedName, out var nameGroup) && nameGroup == headerGroup) ||
                 (c.NormalizedDisplayName.Length > 0 &&
                  SynonymIndex.TryGetValue(c.NormalizedDisplayName, out var dispGroup) && dispGroup == headerGroup)));

            if (match is not null)
            {
                result[hc.Raw] = match.Name;
                usedColumns.Add(match.Name);
            }
        }

        // Pass 3: Levenshtein distance <= 2 (for names length >= 4)
        var fuzzyCandidates = new List<(string Header, string Column, int Distance)>();
        foreach (var hc in uniqueHeaders)
        {
            if (result.ContainsKey(hc.Raw) || hc.Normalized.Length < 4)
                continue;

            foreach (var col in colInfos)
            {
                if (usedColumns.Contains(col.Name))
                    continue;

                var bestDist = int.MaxValue;
                if (col.NormalizedName.Length >= 4)
                {
                    bestDist = Math.Min(bestDist, LevenshteinDistance(hc.Normalized, col.NormalizedName));
                }
                if (col.NormalizedDisplayName.Length >= 4)
                {
                    bestDist = Math.Min(bestDist, LevenshteinDistance(hc.Normalized, col.NormalizedDisplayName));
                }

                if (bestDist <= 2)
                {
                    fuzzyCandidates.Add((hc.Raw, col.Name, bestDist));
                }
            }
        }

        foreach (var candidate in fuzzyCandidates
                     .OrderBy(c => c.Distance)
                     .ThenBy(c => c.Header, StringComparer.OrdinalIgnoreCase))
        {
            if (result.ContainsKey(candidate.Header) || usedColumns.Contains(candidate.Column))
                continue;
            result[candidate.Header] = candidate.Column;
            usedColumns.Add(candidate.Column);
        }

        return result;
    }

    internal static string FoldTurkish(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            sb.Append(ch switch
            {
                'ı' or 'İ' => 'i',
                'ş' or 'Ş' => 's',
                'ğ' or 'Ğ' => 'g',
                'ü' or 'Ü' => 'u',
                'ö' or 'Ö' => 'o',
                'ç' or 'Ç' => 'c',
                _ => ch
            });
        }
        return sb.ToString();
    }

    internal static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
    }

    private sealed record HeaderCandidate(string Raw, string Normalized);
    private sealed record ColumnCandidate(string Name, string NormalizedName, string NormalizedDisplayName);
}
