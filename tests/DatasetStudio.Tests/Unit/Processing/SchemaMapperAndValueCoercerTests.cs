using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Tests.Unit.Processing;

public sealed class SchemaMapperAndValueCoercerTests
{
    [Theory]
    [InlineData("Ürün Fiyatı (TL)", "urunfiyatitl")]
    [InlineData("İSTANBUL_Şehir-Adı", "istanbulsehiradi")]
    [InlineData("ğüşöçı ĞÜŞÖÇİ", "gusocigusoci")]
    [InlineData("  E-Posta Adresi!  ", "epostaadresi")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void NormalizeName_FoldsTurkishAndStripsNonAlphanumerics(string input, string expected)
    {
        Assert.Equal(expected, SchemaMapper.NormalizeName(input));
    }

    [Fact]
    public void Map_MatchesExactSynonymsAndLevenshtein_PreferringOneToOne()
    {
        var columns = new List<ColumnDefinition>
        {
            new() { Name = "title", DisplayName = "Title" },
            new() { Name = "price", DisplayName = "Price" },
            new() { Name = "url", DisplayName = "Source URL" },
            new() { Name = "email", DisplayName = "E-Mail" },
            new() { Name = "category", DisplayName = "Kategori" },
            new() { Name = "description", DisplayName = "Description" },
            new() { Name = "company", DisplayName = "Company" },
            new() { Name = "phone", DisplayName = "Phone" },
            new() { Name = "date", DisplayName = "Date" },
            new() { Name = "content", DisplayName = "Content" },
            new() { Name = "id", DisplayName = "ID" }
        };

        var headers = new[]
        {
            "Başlık",          // synonym -> title
            "FİYAT",           // synonym -> price
            "Kaynak Adresi",   // exact DisplayName? no, not exact -> let's test "Link"
            "Link",            // synonym -> url
            "E-Posta",         // synonym -> email
            "Kategori",        // exact DisplayName -> category
            "descripton",      // Levenshtein distance 1 -> description
            "Firma",           // synonym -> company
            "Telefon",         // synonym -> phone
            "Tarih",           // synonym -> date
            "İçerik",          // synonym -> content
            "ad",              // length < 4, must NOT Levenshtein-match "id"
            "completely_unknown_column_xyz",
            "title"            // duplicate candidate for title; exact match runs in pass 1 before synonym!
        };

        var map = SchemaMapper.Map(headers, columns);

        // Pass 1 takes exact "title" -> title, so "Başlık" shouldn't steal it (one-to-one)
        Assert.Equal("title", map["title"]);
        Assert.False(map.ContainsKey("Başlık"));
        Assert.Equal("price", map["FİYAT"]);
        Assert.Equal("url", map["Link"]);
        Assert.Equal("email", map["E-Posta"]);
        Assert.Equal("category", map["Kategori"]);
        Assert.Equal("description", map["descripton"]);
        Assert.Equal("company", map["Firma"]);
        Assert.Equal("phone", map["Telefon"]);
        Assert.Equal("date", map["Tarih"]);
        Assert.Equal("content", map["İçerik"]);
        Assert.False(map.ContainsKey("ad"));
        Assert.False(map.ContainsKey("completely_unknown_column_xyz"));
    }

    [Fact]
    public void Map_UsesSynonymWhenNoExactMatchPresent()
    {
        var columns = new List<ColumnDefinition>
        {
            new() { Name = "title" },
            new() { Name = "price" },
            new() { Name = "url" },
            new() { Name = "description" }
        };

        var map = SchemaMapper.Map(["Başlık", "Tutar", "Adres", "Açıklama"], columns);

        Assert.Equal("title", map["Başlık"]);
        Assert.Equal("price", map["Tutar"]);
        Assert.Equal("url", map["Adres"]);
        Assert.Equal("description", map["Açıklama"]);
    }

    [Fact]
    public void Map_RejectsLevenshteinDistanceGreaterThanTwo()
    {
        var columns = new List<ColumnDefinition> { new() { Name = "product" } };
        var map = SchemaMapper.Map(["prodxyz"], columns); // distance 3
        Assert.Empty(map);
    }

    [Theory]
    [InlineData(null, ColumnDataType.Integer, true, null)]
    [InlineData("   ", ColumnDataType.Text, true, null)]
    [InlineData("  hello  ", ColumnDataType.Text, true, "hello")]
    [InlineData("  cat A  ", ColumnDataType.Category, true, "cat A")]
    [InlineData("1234", ColumnDataType.Integer, true, "1234")]
    [InlineData("1.234", ColumnDataType.Integer, true, "1234")]
    [InlineData("1,234", ColumnDataType.Integer, true, "1234")]
    [InlineData("1.234.567", ColumnDataType.Integer, true, "1234567")]
    [InlineData("-1,234,567", ColumnDataType.Integer, true, "-1234567")]
    [InlineData("1 234 567", ColumnDataType.Integer, true, "1234567")]
    [InlineData("12.5", ColumnDataType.Integer, false, "12.5")]
    [InlineData("abc", ColumnDataType.Integer, false, "abc")]
    [InlineData("1.234,56", ColumnDataType.Decimal, true, "1234.56")]
    [InlineData("1,234.56", ColumnDataType.Decimal, true, "1234.56")]
    [InlineData("₺1.234,56", ColumnDataType.Decimal, true, "1234.56")]
    [InlineData("-₺1.234,56", ColumnDataType.Decimal, true, "-1234.56")]
    [InlineData("1.234,50 TL", ColumnDataType.Decimal, true, "1234.50")]
    [InlineData("$1,234.56 USD", ColumnDataType.Decimal, true, "1234.56")]
    [InlineData("€ 99,90 EUR", ColumnDataType.Decimal, true, "99.90")]
    [InlineData("£45.5", ColumnDataType.Decimal, true, "45.5")]
    [InlineData("$1,234", ColumnDataType.Decimal, true, "1234")]
    [InlineData("1.234 TL", ColumnDataType.Decimal, true, "1234")]
    [InlineData("nope", ColumnDataType.Decimal, false, "nope")]
    public void Coerce_HandlesTextCategoryIntegerAndDecimal(
        string? raw, ColumnDataType type, bool expectedOk, string? expectedValue)
    {
        var (ok, val) = ValueCoercer.Coerce(raw, type);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedValue, val);
        Assert.Equal(expectedOk, ValueCoercer.IsValid(raw, type));
    }

    [Theory]
    [InlineData("true", true, "true")]
    [InlineData("TRUE", true, "true")]
    [InlineData("1", true, "true")]
    [InlineData("yes", true, "true")]
    [InlineData("Evet", true, "true")]
    [InlineData("y", true, "true")]
    [InlineData("t", true, "true")]
    [InlineData("var", true, "true")]
    [InlineData("false", true, "false")]
    [InlineData("0", true, "false")]
    [InlineData("no", true, "false")]
    [InlineData("hayir", true, "false")]
    [InlineData("hayır", true, "false")]
    [InlineData("HAYIR", true, "false")]
    [InlineData("n", true, "false")]
    [InlineData("f", true, "false")]
    [InlineData("yok", true, "false")]
    [InlineData("maybe", false, "maybe")]
    public void Coerce_HandlesBooleans(string raw, bool expectedOk, string expectedValue)
    {
        var (ok, val) = ValueCoercer.Coerce(raw, ColumnDataType.Boolean);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedValue, val);
    }

    [Theory]
    [InlineData("2024-03-15", true, "2024-03-15")]
    [InlineData("2024-03-15T00:00:00", true, "2024-03-15")]
    [InlineData("2024-03-15T00:00:00Z", true, "2024-03-15")]
    [InlineData("2024-03-15T14:30:00", true, "2024-03-15T14:30:00")]
    [InlineData("15.03.2024", true, "2024-03-15")]
    [InlineData("15/03/2024", true, "2024-03-15")]
    [InlineData("03/15/2024", true, "2024-03-15")]
    [InlineData("2024/03/15", true, "2024-03-15")]
    [InlineData("15-03-2024", true, "2024-03-15")]
    [InlineData("2024", false, "2024")]
    [InlineData("not-a-date", false, "not-a-date")]
    public void Coerce_HandlesDates(string raw, bool expectedOk, string expectedValue)
    {
        var (ok, val) = ValueCoercer.Coerce(raw, ColumnDataType.Date);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedValue, val);
    }

    [Fact]
    public void Coerce_HandlesNonMidnightIsoOffsetDate()
    {
        var (ok, val) = ValueCoercer.Coerce("2024-03-15T14:30:00Z", ColumnDataType.Date);
        Assert.True(ok);
        Assert.NotNull(val);
        Assert.StartsWith("2024-03-15T14:30:00", val);
    }

    [Theory]
    [InlineData("https://example.com/path?a=1", ColumnDataType.Url, true, "https://example.com/path?a=1")]
    [InlineData("http://sub.domain.org", ColumnDataType.Url, true, "http://sub.domain.org")]
    [InlineData("ftp://example.com/file", ColumnDataType.Url, false, "ftp://example.com/file")]
    [InlineData("/relative/path", ColumnDataType.Url, false, "/relative/path")]
    [InlineData("  Alice.Smith@Example.COM  ", ColumnDataType.Email, true, "alice.smith@example.com")]
    [InlineData("not-an-email", ColumnDataType.Email, false, "not-an-email")]
    [InlineData("a@b", ColumnDataType.Email, false, "a@b")]
    public void Coerce_HandlesUrlsAndEmails(string raw, ColumnDataType type, bool expectedOk, string expectedValue)
    {
        var (ok, val) = ValueCoercer.Coerce(raw, type);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedValue, val);
    }

    [Fact]
    public void CoerceRecord_ReturnsOnlySchemaColumnsCaseInsensitively()
    {
        var columns = new List<ColumnDefinition>
        {
            new() { Name = "title", DataType = ColumnDataType.Text },
            new() { Name = "price", DataType = ColumnDataType.Decimal },
            new() { Name = "count", DataType = ColumnDataType.Integer },
            new() { Name = "missing", DataType = ColumnDataType.Text }
        };

        var input = new Dictionary<string, string?>
        {
            ["TITLE"] = "  Widget  ",
            ["Price"] = "₺1.250,50",
            ["COUNT"] = "bad_int",
            ["extra_ignored"] = "should not appear"
        };

        var result = ValueCoercer.CoerceRecord(input, columns);

        Assert.Equal(4, result.Count);
        Assert.Equal("Widget", result["title"]);
        Assert.Equal("1250.50", result["price"]);
        Assert.Equal("bad_int", result["count"]);
        Assert.Null(result["missing"]);
        Assert.False(result.ContainsKey("extra_ignored"));
    }
}
