using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Parsing;

public sealed partial class HtmlParser : IDocumentParser
{
    private readonly IUrlNormalizer _urlNormalizer;

    public HtmlParser(IUrlNormalizer urlNormalizer)
    {
        _urlNormalizer = urlNormalizer;
    }

    public bool CanParse(DocumentKind kind) => kind == DocumentKind.Html;

    public ParsedDocument Parse(byte[] content, Uri? baseUrl = null)
    {
        var html = DecodeUtf8(content);
        var parser = new AngleSharp.Html.Parser.HtmlParser();
        using var dom = parser.ParseDocument(html);

        var result = new ParsedDocument
        {
            Kind = DocumentKind.Html,
            Title = CleanWhitespace(dom.Title),
            RawHtml = html
        };

        // 1. JSON-LD
        foreach (var script in dom.QuerySelectorAll("script[type=\"application/ld+json\"]"))
        {
            var raw = script.TextContent?.Trim();
            if (!string.IsNullOrWhiteSpace(raw))
                result.JsonLd.Add(raw);
        }

        // 2. Resolved absolute HTTP/HTTPS links
        var seenLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var anchor in dom.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href))
                continue;

            string resolved;
            if (baseUrl is not null)
            {
                resolved = _urlNormalizer.ResolveAbsolute(baseUrl, href);
            }
            else if (_urlNormalizer.TryNormalize(href, out var norm, out _))
            {
                resolved = norm;
            }
            else
            {
                continue;
            }

            if (!string.IsNullOrEmpty(resolved) && seenLinks.Add(resolved))
            {
                result.Links.Add(resolved);
            }
        }

        // 3. Tables (avoid double-counting nested tables)
        foreach (var tableEl in dom.QuerySelectorAll("table"))
        {
            var parsedTable = ExtractTable(tableEl);
            if (parsedTable is not null)
                result.Tables.Add(parsedTable);
        }

        // 4. Visible text without script/style/nav/noscript/svg
        var body = dom.Body?.Clone(true) as IElement ?? dom.DocumentElement?.Clone(true) as IElement;
        if (body is not null)
        {
            foreach (var junk in body.QuerySelectorAll("script, style, nav, noscript, svg").ToList())
            {
                junk.Remove();
            }
            result.Text = ExtractVisibleText(body);
        }

        return result;
    }

    private static ParsedTable? ExtractTable(IElement tableEl)
    {
        var ownRows = tableEl.QuerySelectorAll("tr")
            .Where(tr => tr.Closest("table") == tableEl)
            .ToList();

        if (ownRows.Count == 0)
            return null;

        var theadRow = ownRows.FirstOrDefault(tr => tr.ParentElement?.TagName.Equals("THEAD", StringComparison.OrdinalIgnoreCase) == true);
        IElement headerRow;
        int startIndex;

        if (theadRow is not null)
        {
            headerRow = theadRow;
            startIndex = ownRows.IndexOf(theadRow) + 1;
        }
        else
        {
            headerRow = ownRows[0];
            startIndex = 1;
        }

        var headerCells = headerRow.Children
            .Where(c => c.TagName.Equals("TH", StringComparison.OrdinalIgnoreCase) || c.TagName.Equals("TD", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (headerCells.Count == 0)
            return null;

        var headers = new List<string>(headerCells.Count);
        for (var i = 0; i < headerCells.Count; i++)
        {
            var text = CleanWhitespace(headerCells[i].TextContent);
            headers.Add(string.IsNullOrEmpty(text) ? $"Column{i + 1}" : text);
        }

        var rows = new List<List<string?>>();
        for (var r = startIndex; r < ownRows.Count; r++)
        {
            var tr = ownRows[r];
            if (tr == headerRow)
                continue;

            var cells = tr.Children
                .Where(c => c.TagName.Equals("TD", StringComparison.OrdinalIgnoreCase) || c.TagName.Equals("TH", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (cells.Count == 0)
                continue;

            var row = new List<string?>(Math.Max(headers.Count, cells.Count));
            var hasValue = false;
            for (var c = 0; c < cells.Count; c++)
            {
                var val = CleanWhitespace(cells[c].TextContent);
                if (!string.IsNullOrEmpty(val))
                {
                    hasValue = true;
                    row.Add(val);
                }
                else
                {
                    row.Add(null);
                }
            }

            while (row.Count < headers.Count)
                row.Add(null);

            if (hasValue)
                rows.Add(row);
        }

        if (rows.Count == 0 && headers.All(h => h.StartsWith("Column", StringComparison.Ordinal)))
            return null;

        return new ParsedTable { Headers = headers, Rows = rows };
    }

    private static string ExtractVisibleText(IElement root)
    {
        var sb = new StringBuilder();
        AppendNodeText(root, sb);
        return MultiNewlineRegex().Replace(sb.ToString(), "\n\n").Trim();
    }

    private static void AppendNodeText(INode node, StringBuilder sb)
    {
        if (node is IText textNode)
        {
            var cleaned = CleanWhitespace(textNode.TextContent);
            if (!string.IsNullOrEmpty(cleaned))
            {
                if (sb.Length > 0 && sb[^1] is not (' ' or '\n'))
                    sb.Append(' ');
                sb.Append(cleaned);
            }
            return;
        }

        if (node is IElement el)
        {
            var tag = el.TagName.ToUpperInvariant();
            if (tag is "BR")
            {
                sb.Append('\n');
                return;
            }

            var isBlock = tag is "P" or "DIV" or "SECTION" or "ARTICLE" or "LI" or "TR" or "H1" or "H2" or "H3" or "H4" or "H5" or "H6" or "BLOCKQUOTE" or "HEADER" or "FOOTER" or "PRE";
            if (isBlock && sb.Length > 0 && sb[^1] != '\n')
                sb.Append('\n');

            foreach (var child in el.ChildNodes)
                AppendNodeText(child, sb);

            if (isBlock && sb.Length > 0 && sb[^1] != '\n')
                sb.Append('\n');
        }
    }

    internal static string CleanWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return WhitespaceRegex().Replace(value, " ").Trim();
    }

    internal static string DecodeUtf8(byte[] content)
    {
        if (content.Length == 0)
            return string.Empty;

        using var ms = new MemoryStream(content, writable: false);
        using var reader = new StreamReader(ms, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiNewlineRegex();
}
