using System.Text;
using System.Collections.Concurrent;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace DatasetStudio.Tests.E2E;

public sealed class FixtureWebServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, int> _flakyAttempts = new(StringComparer.OrdinalIgnoreCase);

    public string BaseUrl { get; private set; } = string.Empty;
    public bool FailControlled { get; set; } = true;
    public int SlowDelayMs { get; set; } = 2000;

    public int GetFlakyAttempts(string key = "default") =>
        _flakyAttempts.TryGetValue(key, out var c) ? c : 0;

    public void ResetFlaky() => _flakyAttempts.Clear();

    private FixtureWebServer(WebApplication app)
    {
        _app = app;
    }

    public static async Task<FixtureWebServer> StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        var fixture = new FixtureWebServer(app);
        fixture.MapEndpoints(app);

        await app.StartAsync(ct);

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
        fixture.BaseUrl = addresses.First().TrimEnd('/');

        return fixture;
    }

    public static byte[] BuildSampleCsvBytes()
    {
        var csv = """
            name,price,currency,rating,category,url
            "İstanbul Kahve Öğütücü",1250.50,TRY,4.8,Mutfak,https://example.local/coffee-grinder
            "Şekerlik Özel Tasarım",349.90,TRY,4.5,Ev Dekor,https://example.local/sugar-bowl
            "Çaydanlık Takımı",890.00,TRY,4.7,Mutfak,https://example.local/teapot
            """;
        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(csv);
        var result = new byte[bom.Length + body.Length];
        Buffer.BlockCopy(bom, 0, result, 0, bom.Length);
        Buffer.BlockCopy(body, 0, result, bom.Length, body.Length);
        return result;
    }

    public static byte[] BuildSampleJsonBytes()
    {
        var json = """
            [
              { "name": "Wireless Mouse", "price": 29.99, "currency": "USD", "rating": 4.4, "category": "Electronics", "url": "https://example.local/mouse" },
              { "name": "Mechanical Keyboard", "price": 119.50, "currency": "USD", "rating": 4.9, "category": "Electronics", "url": "https://example.local/keyboard" }
            ]
            """;
        return Encoding.UTF8.GetBytes(json);
    }

    public static byte[] BuildSampleJsonlBytes()
    {
        var jsonl = """
            {"name":"Güneş Gözlüğü","price":750,"currency":"TRY","rating":4.2,"category":"Aksesuar","url":"https://example.local/sunglasses"}
            {"name":"Deri Cüzdan","price":420,"currency":"TRY","rating":4.6,"category":"Aksesuar","url":"https://example.local/wallet"}
            """;
        return Encoding.UTF8.GetBytes(jsonl);
    }

    public static byte[] BuildSampleXlsxBytes()
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Products");
        ws.Cell(1, 1).Value = "name";
        ws.Cell(1, 2).Value = "price";
        ws.Cell(1, 3).Value = "currency";
        ws.Cell(1, 4).Value = "rating";
        ws.Cell(1, 5).Value = "category";
        ws.Cell(1, 6).Value = "url";

        ws.Cell(2, 1).Value = "Akıllı Saat";
        ws.Cell(2, 2).Value = 4500.0;
        ws.Cell(2, 3).Value = "TRY";
        ws.Cell(2, 4).Value = 4.3;
        ws.Cell(2, 5).Value = "Teknoloji";
        ws.Cell(2, 6).Value = "https://example.local/watch";

        ws.Cell(3, 1).Value = "Bluetooth Kulaklık";
        ws.Cell(3, 2).Value = 1850.0;
        ws.Cell(3, 3).Value = "TRY";
        ws.Cell(3, 4).Value = 4.6;
        ws.Cell(3, 5).Value = "Teknoloji";
        ws.Cell(3, 6).Value = "https://example.local/headphones";

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static byte[] BuildSamplePdfBytes()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Dataset Studio E2E PDF Fixture", 14, new PdfPoint(50, 780), font);
        page.AddText("name: Portable Monitor | price: 299.99 | currency: USD | rating: 4.5 | category: Tech", 11, new PdfPoint(50, 750), font);
        page.AddText("name: USB-C Dock | price: 89.50 | currency: USD | rating: 4.2 | category: Tech", 11, new PdfPoint(50, 730), font);
        return builder.Build();
    }

    private void MapEndpoints(WebApplication app)
    {
        app.MapGet("/robots.txt", () => Results.Text("User-agent: *\nAllow: /\n", "text/plain"));

        app.MapGet("/", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head><title>Fixture Catalog Root</title></head>
            <body>
              <h1>Root Product Catalog</h1>
              <p>Welcome to the Dataset Studio E2E test catalog with detailed product records.</p>
              <table>
                <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
                <tbody>
                  <tr><td>Alpha Laptop</td><td>1499.99</td><td>USD</td><td>4.7</td><td>Computers</td><td>https://example.local/alpha-laptop</td></tr>
                  <tr><td>Beta Tablet</td><td>699.00</td><td>USD</td><td>4.3</td><td>Computers</td><td>https://example.local/beta-tablet</td></tr>
                  <tr><td>Gamma Phone</td><td>899.50</td><td>USD</td><td>4.8</td><td>Phones</td><td>https://example.local/gamma-phone</td></tr>
                  <tr><td>Gamma Phone</td><td>899.50</td><td>USD</td><td>4.8</td><td>Phones</td><td>https://example.local/gamma-phone</td></tr>
                </tbody>
              </table>
              <nav>
                <a href="/page2">Next Page (Depth 1)</a>
                <a href="/flaky">Flaky Page</a>
              </nav>
            </body>
            </html>
            """, "text/html; charset=utf-8"));

        app.MapGet("/page2", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head><title>Fixture Catalog Page 2</title></head>
            <body>
              <h1>Page 2 Products</h1>
              <p>Second level catalog page with additional Turkish and international products.</p>
              <table>
                <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
                <tbody>
                  <tr><td>Delta Camera</td><td>1200.00</td><td>EUR</td><td>4.6</td><td>Photo</td><td>https://example.local/delta-camera</td></tr>
                  <tr><td>  Epsilon Tripod  </td><td>150.00</td><td>EUR</td><td>4.1</td><td>Photo</td><td>https://example.local/epsilon-tripod</td></tr>
                  <tr><td>Zeta Microphone</td><td></td><td>USD</td><td>4.9</td><td>Audio</td><td>https://example.local/zeta-mic</td></tr>
                </tbody>
              </table>
              <a href="/page3">Page 3 (Depth 2)</a>
            </body>
            </html>
            """, "text/html; charset=utf-8"));

        app.MapGet("/page3", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head><title>Fixture Catalog Page 3</title></head>
            <body>
              <h1>Page 3 Products</h1>
              <p>Depth 2 catalog page with extra items for crawl verification.</p>
              <table>
                <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
                <tbody>
                  <tr><td>Eta Lamp</td><td>45.00</td><td>USD</td><td>4.0</td><td>Home</td><td>https://example.local/eta-lamp</td></tr>
                  <tr><td>Theta Chair</td><td>320.00</td><td>USD</td><td>4.4</td><td>Furniture</td><td>https://example.local/theta-chair</td></tr>
                </tbody>
              </table>
            </body>
            </html>
            """, "text/html; charset=utf-8"));

        app.MapGet("/data.csv", () => Results.File(BuildSampleCsvBytes(), "text/csv; charset=utf-8", "data.csv"));
        app.MapGet("/data.json", () => Results.File(BuildSampleJsonBytes(), "application/json; charset=utf-8", "data.json"));
        app.MapGet("/data.jsonl", () => Results.File(BuildSampleJsonlBytes(), "application/x-ndjson; charset=utf-8", "data.jsonl"));
        app.MapGet("/data.xlsx", () => Results.File(BuildSampleXlsxBytes(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "data.xlsx"));
        app.MapGet("/data.pdf", () => Results.File(BuildSamplePdfBytes(), "application/pdf", "data.pdf"));

        app.MapGet("/large-dataset.csv", () =>
        {
            var sb = new StringBuilder();
            sb.AppendLine("id,age,income,city");
            for (var i = 1; i <= 2500; i++)
                sb.AppendLine($"{i},{20 + (i % 45)},{30000 + (i * 15)},{(i % 2 == 0 ? "Istanbul" : "Ankara")}");
            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            return Results.File(bytes, "text/csv; charset=utf-8", "large-dataset.csv", enableRangeProcessing: true);
        });

        app.MapGet("/bundle.zip", () =>
        {
            using var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var train = zip.CreateEntry("train.csv");
                using (var sw = new StreamWriter(train.Open(), Encoding.UTF8))
                {
                    sw.WriteLine("id,name,label");
                    for (var i = 1; i <= 300; i++) sw.WriteLine($"{i},TrainItem{i},A");
                }
                var test = zip.CreateEntry("test.csv");
                using (var sw = new StreamWriter(test.Open(), Encoding.UTF8))
                {
                    sw.WriteLine("id,name,label");
                    for (var i = 301; i <= 400; i++) sw.WriteLine($"{i},TestItem{i},B");
                }
            }
            return Results.File(ms.ToArray(), "application/zip", "bundle.zip", enableRangeProcessing: true);
        });

        app.MapGet("/empty-page", () => Results.Content("""
            <!DOCTYPE html>
            <html><head><title>Empty Info Page</title></head>
            <body><p>Welcome. Nothing structured here.</p></body></html>
            """, "text/html; charset=utf-8"));

        app.MapGet("/flaky", () =>
        {
            var attempt = _flakyAttempts.AddOrUpdate("default", 1, (_, prev) => prev + 1);
            if (attempt <= 2)
            {
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            return Results.Content("""
                <!DOCTYPE html>
                <html><head><title>Flaky Recovered</title></head>
                <body>
                  <h1>Flaky Endpoint Recovered</h1>
                  <p>Succeeded after transient HTTP 500 failures.</p>
                  <table>
                    <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
                    <tbody>
                      <tr><td>Flaky Survivor</td><td>77.77</td><td>USD</td><td>4.9</td><td>Retry</td><td>https://example.local/flaky-survivor</td></tr>
                    </tbody>
                  </table>
                </body></html>
                """, "text/html; charset=utf-8");
        });

        app.MapGet("/controlled-fail", () =>
        {
            if (FailControlled)
            {
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            return Results.Content("""
                <!DOCTYPE html>
                <html><head><title>Controlled Recovery</title></head>
                <body>
                  <h1>Recovered After Retry</h1>
                  <table>
                    <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
                    <tbody>
                      <tr><td>Retry Item</td><td>99.00</td><td>USD</td><td>4.5</td><td>Retry</td><td>https://example.local/retry-item</td></tr>
                    </tbody>
                  </table>
                </body></html>
                """, "text/html; charset=utf-8");
        });

        app.MapGet("/slow", async (CancellationToken ct) =>
        {
            await Task.Delay(SlowDelayMs, ct);
            return BuildSlowHtml("slow");
        });

        app.MapGet("/slow/{id}", async (string id, CancellationToken ct) =>
        {
            await Task.Delay(SlowDelayMs, ct);
            return BuildSlowHtml(id);
        });

        app.MapGet("/crash-item", () => Results.Content("""
            <!DOCTYPE html>
            <html><head><title>Crash Recovery Item</title></head>
            <body>
              <h1>Crash Recovery</h1>
              <table>
                <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
                <tbody>
                  <tr><td>Recovered Widget</td><td>55.00</td><td>USD</td><td>4.7</td><td>Recovery</td><td>https://example.local/recovered</td></tr>
                </tbody>
              </table>
            </body></html>
            """, "text/html; charset=utf-8"));
    }

    private static IResult BuildSlowHtml(string id) => Results.Content($$"""
        <!DOCTYPE html>
        <html><head><title>Slow Page {{id}}</title></head>
        <body>
          <h1>Slow Page {{id}}</h1>
          <table>
            <thead><tr><th>name</th><th>price</th><th>currency</th><th>rating</th><th>category</th><th>url</th></tr></thead>
            <tbody>
              <tr><td>Slow Item {{id}}</td><td>10.00</td><td>USD</td><td>4.0</td><td>Slow</td><td>https://example.local/slow/{{id}}</td></tr>
            </tbody>
          </table>
        </body></html>
        """, "text/html; charset=utf-8");

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
    }
}
