using System.Globalization;
using DatasetStudio.Web.Localization;

namespace DatasetStudio.Tests.Unit.Web;

public sealed class LocalizationParityTests
{
    [Fact]
    public void EnAndTr_HaveExactKeyParity_AndNonEmptyValues()
    {
        var factory = new JsonStringLocalizerFactory(typeof(SharedResource).Assembly);
        var en = factory.GetDictionary("en");
        var tr = factory.GetDictionary("tr");

        Assert.NotEmpty(en);
        Assert.NotEmpty(tr);

        var enKeys = new HashSet<string>(en.Keys, StringComparer.OrdinalIgnoreCase);
        var trKeys = new HashSet<string>(tr.Keys, StringComparer.OrdinalIgnoreCase);

        var missingInTr = enKeys.Except(trKeys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();
        var missingInEn = trKeys.Except(enKeys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();

        Assert.True(missingInTr.Count == 0, $"Keys present in EN but missing in TR: {string.Join(", ", missingInTr)}");
        Assert.True(missingInEn.Count == 0, $"Keys present in TR but missing in EN: {string.Join(", ", missingInEn)}");

        var emptyEn = en.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
        var emptyTr = tr.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();

        Assert.Empty(emptyEn);
        Assert.Empty(emptyTr);
    }

    [Fact]
    public void Localizer_ResolvesTurkishAndEnglish_AndFallsBackToKey()
    {
        var factory = new JsonStringLocalizerFactory(typeof(SharedResource).Assembly);
        var localizer = factory.Create(typeof(SharedResource));

        var prevUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("tr-TR");
            Assert.Equal("Kontrol Paneli", localizer["nav.dashboard"].Value);
            Assert.False(localizer["nav.dashboard"].ResourceNotFound);

            CultureInfo.CurrentUICulture = new CultureInfo("en-US");
            Assert.Equal("Dashboard", localizer["nav.dashboard"].Value);
            Assert.False(localizer["nav.dashboard"].ResourceNotFound);

            var missing = localizer["nonexistent.sample.key"];
            Assert.Equal("nonexistent.sample.key", missing.Value);
            Assert.True(missing.ResourceNotFound);
        }
        finally
        {
            CultureInfo.CurrentUICulture = prevUi;
        }
    }
}
