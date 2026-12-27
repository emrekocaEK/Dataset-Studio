using System.Text;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Connectors;
using DatasetStudio.Infrastructure.Parsing;

namespace DatasetStudio.Tests.Unit.Parsing;

public sealed class HtmlParserTests
{
    private readonly HtmlParser _parser = new(new UrlNormalizer());

    [Fact]
    public void Parse_ExtractsTitleTextTablesLinksJsonLdAndRawHtml()
    {
        const string html = """
            <!DOCTYPE html>
            <html>
            <head>
              <title>  Sample Products  </title>
              <style>.hidden { display: none; }</style>
              <script type="application/ld+json">{"@context":"https://schema.org","@type":"Product","name":"Widget","price":"9.99"}</script>
              <script>console.log('should not appear in text');</script>
            </head>
            <body>
              <nav>Home | About | Contact</nav>
              <noscript>Enable JS</noscript>
              <svg><text>SVG Noise</text></svg>
              <h1>Welcome</h1>
              <p>Visible description text.</p>
              <a href="/items/1#top">Item 1</a>
              <a href="https://OTHER.COM:443/page">External</a>
              <a href="mailto:info@example.com">Email</a>
              <a href="javascript:void(0)">JS</a>
              <table id="products">
                <thead><tr><th>Name</th><th>Price</th></tr></thead>
                <tbody>
                  <tr><td>Widget A</td><td>12.50</td></tr>
                  <tr><td>Widget B</td><td>25.00</td></tr>
                </tbody>
              </table>
              <table id="no-thead">
                <tr><td>City</td><td>Pop</td></tr>
                <tr><td>Istanbul</td><td>15000000</td></tr>
              </table>
            </body>
            </html>
            """;

        var bytes = Encoding.UTF8.GetBytes(html);
        var doc = _parser.Parse(bytes, new Uri("https://Example.com/catalog/"));

        Assert.Equal(DocumentKind.Html, doc.Kind);
        Assert.Equal("Sample Products", doc.Title);
        Assert.Equal(html, doc.RawHtml);

        Assert.Contains("Welcome", doc.Text);
        Assert.Contains("Visible description text.", doc.Text);
        Assert.DoesNotContain("should not appear", doc.Text);
        Assert.DoesNotContain("display: none", doc.Text);
        Assert.DoesNotContain("Home | About", doc.Text);
        Assert.DoesNotContain("Enable JS", doc.Text);
        Assert.DoesNotContain("SVG Noise", doc.Text);

        Assert.Single(doc.JsonLd);
        Assert.Contains("\"name\":\"Widget\"", doc.JsonLd[0]);

        Assert.Equal(2, doc.Links.Count);
        Assert.Contains("https://example.com/items/1", doc.Links);
        Assert.Contains("https://other.com/page", doc.Links);

        Assert.Equal(2, doc.Tables.Count);
        Assert.Equal(["Name", "Price"], doc.Tables[0].Headers);
        Assert.Equal(2, doc.Tables[0].Rows.Count);
        Assert.Equal(["Widget A", "12.50"], doc.Tables[0].Rows[0]);
        Assert.Equal(["City", "Pop"], doc.Tables[1].Headers);
        Assert.Equal(["Istanbul", "15000000"], doc.Tables[1].Rows[0]);
    }
}
