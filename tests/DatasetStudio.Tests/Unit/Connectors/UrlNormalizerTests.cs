using DatasetStudio.Infrastructure.Connectors;

namespace DatasetStudio.Tests.Unit.Connectors;

public sealed class UrlNormalizerTests
{
    private readonly UrlNormalizer _normalizer = new();

    [Theory]
    [InlineData("  HTTPS://EXAMPLE.COM:443/path/to/page#section  ", "https://example.com/path/to/page", "example.com")]
    [InlineData("http://Example.ORG:80", "http://example.org/", "example.org")]
    [InlineData("https://sub.domain.com:8443/data?a=1&b=2#top", "https://sub.domain.com:8443/data?a=1&b=2", "sub.domain.com")]
    [InlineData("http://localhost:5000", "http://localhost:5000/", "localhost")]
    [InlineData("http://127.0.0.1:8080/items#frag", "http://127.0.0.1:8080/items", "127.0.0.1")]
    public void TryNormalize_ValidUrls_NormalizesCorrectly(string input, string expectedUrl, string expectedDomain)
    {
        var ok = _normalizer.TryNormalize(input, out var normalized, out var domain);

        Assert.True(ok);
        Assert.Equal(expectedUrl, normalized);
        Assert.Equal(expectedDomain, domain);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://example.com/file.csv")]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:test@example.com")]
    [InlineData("/relative/path")]
    [InlineData("not a url")]
    public void TryNormalize_InvalidOrUnsupportedUrls_ReturnsFalse(string input)
    {
        var ok = _normalizer.TryNormalize(input, out var normalized, out var domain);

        Assert.False(ok);
        Assert.Equal(string.Empty, normalized);
        Assert.Equal(string.Empty, domain);
    }

    [Fact]
    public void ResolveAbsolute_ResolvesRelativeAndRejectsNonHttp()
    {
        var baseUri = new Uri("https://Example.COM/dir/page.html");

        Assert.Equal("https://example.com/dir/next.html", _normalizer.ResolveAbsolute(baseUri, "next.html#sec"));
        Assert.Equal("https://example.com/root.csv", _normalizer.ResolveAbsolute(baseUri, "/root.csv"));
        Assert.Equal("https://other.org/a", _normalizer.ResolveAbsolute(baseUri, "https://OTHER.ORG:443/a"));
        Assert.Equal(string.Empty, _normalizer.ResolveAbsolute(baseUri, "mailto:a@b.com"));
        Assert.Equal(string.Empty, _normalizer.ResolveAbsolute(baseUri, "javascript:void(0)"));
    }
}
