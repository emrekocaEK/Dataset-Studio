using System.Text;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Parsing;

namespace DatasetStudio.Tests.Unit.Parsing;

public sealed class DocumentTypeDetectorTests
{
    private readonly DocumentTypeDetector _detector = new();

    [Fact]
    public void Detect_MagicBytes_TakePriority()
    {
        byte[] pdfBytes = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34];
        byte[] xlsxBytes = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00];

        Assert.Equal(DocumentKind.Pdf, _detector.Detect("https://example.com/file.bin", "application/octet-stream", pdfBytes));
        Assert.Equal(DocumentKind.Xlsx, _detector.Detect("https://example.com/data", "application/octet-stream", xlsxBytes));
    }

    [Theory]
    [InlineData("https://example.com/page", "text/html; charset=utf-8", DocumentKind.Html)]
    [InlineData("https://example.com/data", "text/csv", DocumentKind.Csv)]
    [InlineData("https://example.com/api", "application/json; charset=utf-8", DocumentKind.Json)]
    [InlineData("https://example.com/api.jsonl", "application/json", DocumentKind.Jsonl)]
    [InlineData("https://example.com/stream", "application/x-ndjson", DocumentKind.Jsonl)]
    [InlineData("https://example.com/report", "application/pdf", DocumentKind.Pdf)]
    [InlineData("https://example.com/sheet", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", DocumentKind.Xlsx)]
    public void Detect_ContentType_ReturnsExpectedKind(string url, string contentType, DocumentKind expected)
    {
        Assert.Equal(expected, _detector.Detect(url, contentType, []));
    }

    [Theory]
    [InlineData("https://example.com/items.csv?token=abc#row1", DocumentKind.Csv)]
    [InlineData("https://example.com/items.json?v=2", DocumentKind.Json)]
    [InlineData("https://example.com/items.ndjson", DocumentKind.Jsonl)]
    [InlineData("report.xlsx", DocumentKind.Xlsx)]
    [InlineData("doc.pdf", DocumentKind.Pdf)]
    [InlineData("index.html", DocumentKind.Html)]
    [InlineData("notes.txt", DocumentKind.Text)]
    public void Detect_Extension_ReturnsExpectedKind(string urlOrFile, DocumentKind expected)
    {
        Assert.Equal(expected, _detector.Detect(urlOrFile, null, []));
    }

    [Fact]
    public void Detect_SniffsHtmlAndJsonFromBytes()
    {
        var html = Encoding.UTF8.GetBytes("\uFEFF  <!DOCTYPE html><html><body>Hi</body></html>");
        var json = Encoding.UTF8.GetBytes("  [{\"a\":1}]");

        Assert.Equal(DocumentKind.Html, _detector.Detect(null, null, html));
        Assert.Equal(DocumentKind.Json, _detector.Detect(null, null, json));
    }
}
