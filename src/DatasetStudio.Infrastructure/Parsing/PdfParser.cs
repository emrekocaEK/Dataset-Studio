using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed class PdfParser : IDocumentParser
{
    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Pdf;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var doc = new ParsedDocument { Kind = DocumentKind.Pdf };
        if (content.Length == 0)
            return doc;

        using var pdf = PdfDocument.Open(content);
        doc.Title = string.IsNullOrWhiteSpace(pdf.Information?.Title) ? null : pdf.Information.Title.Trim();

        var sb = new StringBuilder();
        foreach (var page in pdf.GetPages())
        {
            string? pageText;
            try
            {
                pageText = ContentOrderTextExtractor.GetText(page);
            }
            catch
            {
                pageText = page.Text;
            }

            if (string.IsNullOrWhiteSpace(pageText))
                pageText = page.Text;

            var trimmed = pageText?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                if (sb.Length > 0)
                    sb.Append("\n\n");
                sb.Append(trimmed);
            }
        }

        doc.Text = sb.ToString();
        return doc;
    }
}
