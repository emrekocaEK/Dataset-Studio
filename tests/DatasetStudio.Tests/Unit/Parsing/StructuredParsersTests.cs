using System.Text;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Infrastructure.Parsing;

namespace DatasetStudio.Tests.Unit.Parsing;

public sealed class StructuredParsersTests
{
    [Theory]
    [InlineData("name,age,city\nAlice,30,Istanbul\nBob,25,Ankara")]
    [InlineData("name;age;city\nAlice;30;Istanbul\nBob;25;Ankara")]
    [InlineData("name\tage\tcity\nAlice\t30\tIstanbul\nBob\t25\tAnkara")]
    [InlineData("name|age|city\nAlice|30|Istanbul\nBob|25|Ankara")]
    public void CsvParser_AutoDetectsDelimiters(string csvContent)
    {
        var parser = new CsvParser();
        var doc = parser.Parse(Encoding.UTF8.GetBytes(csvContent));

        Assert.Equal(DocumentKind.Csv, doc.Kind);
        Assert.Single(doc.Tables);
        var table = doc.Tables[0];
        Assert.Equal(["name", "age", "city"], table.Headers);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(["Alice", "30", "Istanbul"], table.Rows[0]);
        Assert.Equal(["Bob", "25", "Ankara"], table.Rows[1]);
    }

    [Fact]
    public void CsvParser_HandlesUtf8BomAndQuotedDelimiters()
    {
        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes("\"id\",\"name, full\",\"note\"\n1,\"Doe, Jane\",\"a;b;c\"");
        var bytes = bom.Concat(body).ToArray();

        var doc = new CsvParser().Parse(bytes);

        Assert.Single(doc.Tables);
        Assert.Equal(["id", "name, full", "note"], doc.Tables[0].Headers);
        Assert.Equal(["1", "Doe, Jane", "a;b;c"], doc.Tables[0].Rows[0]);
    }

    [Fact]
    public void JsonParser_FlattensNestedObjectsAndHandlesWrappedArraysAndSingleObject()
    {
        var parser = new JsonParser();

        var wrappedJson = """
            {
              "meta": { "page": 1 },
              "items": [
                { "id": 1, "user": { "name": "Alice", "role": "admin" }, "tags": ["a", "b"] },
                { "id": 2, "user": { "name": "Bob" }, "active": true }
              ]
            }
            """;

        var doc = parser.Parse(Encoding.UTF8.GetBytes(wrappedJson));
        Assert.Single(doc.Tables);
        var table = doc.Tables[0];
        Assert.Contains("id", table.Headers);
        Assert.Contains("user.name", table.Headers);
        Assert.Contains("user.role", table.Headers);
        Assert.Contains("tags", table.Headers);
        Assert.Contains("active", table.Headers);
        Assert.Equal(2, table.Rows.Count);

        var nameIdx = table.Headers.IndexOf("user.name");
        var tagsIdx = table.Headers.IndexOf("tags");
        var activeIdx = table.Headers.IndexOf("active");
        Assert.Equal("Alice", table.Rows[0][nameIdx]);
        Assert.Equal("a, b", table.Rows[0][tagsIdx]);
        Assert.Equal("Bob", table.Rows[1][nameIdx]);
        Assert.Equal("true", table.Rows[1][activeIdx]);

        var singleObj = """{"title":"Hello","stats":{"views":42}}""";
        var singleDoc = parser.Parse(Encoding.UTF8.GetBytes(singleObj));
        Assert.Single(singleDoc.Tables);
        Assert.Equal(["title", "stats.views"], singleDoc.Tables[0].Headers);
        Assert.Equal(["Hello", "42"], singleDoc.Tables[0].Rows[0]);
    }

    [Fact]
    public void JsonlParser_ParsesLineByLineWithUnionOfHeadersAndSkipsBadLines()
    {
        const string jsonl = """
            {"a":1,"nested":{"x":"hi"}}
            not valid json
            {"a":2,"b":"extra"}

            """;

        var doc = new JsonlParser().Parse(Encoding.UTF8.GetBytes(jsonl));
        Assert.Equal(DocumentKind.Jsonl, doc.Kind);
        Assert.Single(doc.Tables);
        var table = doc.Tables[0];
        Assert.Equal(["a", "nested.x", "b"], table.Headers);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(["1", "hi", null], table.Rows[0]);
        Assert.Equal(["2", null, "extra"], table.Rows[1]);
    }
}
