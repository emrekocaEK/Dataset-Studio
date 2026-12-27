using ClosedXML.Excel;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Parsing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace DatasetStudio.Tests.Unit.Parsing;

public sealed class BinaryParsersTests
{
    [Fact]
    public void XlsxParser_ParsesAllWorksheets()
    {
        using var wb = new XLWorkbook();
        var s1 = wb.Worksheets.Add("Products");
        s1.Cell(1, 1).Value = "Name";
        s1.Cell(1, 2).Value = "Price";
        s1.Cell(1, 3).Value = "InStock";
        s1.Cell(2, 1).Value = "Laptop";
        s1.Cell(2, 2).Value = 1299.5;
        s1.Cell(2, 3).Value = true;

        var s2 = wb.Worksheets.Add("Dates");
        s2.Cell(1, 1).Value = "Event";
        s2.Cell(1, 2).Value = "Date";
        s2.Cell(2, 1).Value = "Launch";
        s2.Cell(2, 2).Value = new DateTime(2026, 5, 10);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);

        var doc = new XlsxParser().Parse(ms.ToArray());

        Assert.Equal(DocumentKind.Xlsx, doc.Kind);
        Assert.Equal(2, doc.Tables.Count);

        Assert.Equal(["Name", "Price", "InStock"], doc.Tables[0].Headers);
        Assert.Equal(["Laptop", "1299.5", "true"], doc.Tables[0].Rows[0]);

        Assert.Equal(["Event", "Date"], doc.Tables[1].Headers);
        Assert.Equal(["Launch", "2026-05-10"], doc.Tables[1].Rows[0]);
    }

    [Fact]
    public void PdfParser_ExtractsTextFromMultiplePages()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        var page1 = builder.AddPage(PageSize.A4);
        page1.AddText("First page dataset content.", 12, new PdfPoint(50, 750), font);

        var page2 = builder.AddPage(PageSize.A4);
        page2.AddText("Second page summary table.", 12, new PdfPoint(50, 750), font);

        var pdfBytes = builder.Build();
        var doc = new PdfParser().Parse(pdfBytes);

        Assert.Equal(DocumentKind.Pdf, doc.Kind);
        Assert.Contains("First page dataset content.", doc.Text);
        Assert.Contains("Second page summary table.", doc.Text);
    }
}
