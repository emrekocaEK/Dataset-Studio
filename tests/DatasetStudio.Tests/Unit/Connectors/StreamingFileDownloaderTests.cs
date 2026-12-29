using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Connectors;
using DatasetStudio.Infrastructure.Research;
using Microsoft.Extensions.Options;

namespace DatasetStudio.Tests.Unit.Connectors;

public sealed class StreamingFileDownloaderTests : IDisposable
{
    private readonly string _tempDir;

    public StreamingFileDownloaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ds_dl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ConcurrentDownloads_SameUrl_DistinctSourceIds_NeverCollideOnPartFile()
    {
        var payload = BuildDeterministicPayload(128 * 1024);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var handler = new DelegateHandler(async (req, ct) =>
        {
            await Task.Delay(25, ct);
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            resp.Content.Headers.ContentLength = payload.Length;
            return resp;
        });

        var downloader = CreateDownloader(handler, maxConcurrent: 4);
        var projectId = Guid.NewGuid();
        var uri = new Uri("https://example.test/shared-dataset.csv");

        var tasks = Enumerable.Range(0, 4).Select(i => downloader.DownloadToStorageAsync(
            new StreamingDownloadRequest(
                Uri: uri,
                ProjectId: projectId,
                FetchId: Guid.NewGuid(),
                OriginalFileName: $"copy_{i}.csv",
                SourceId: Guid.NewGuid(),
                MaxRetries: 2,
                BaseRetryDelayMs: 50)));

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r =>
        {
            Assert.True(r.Success, $"Expected success, got error: {r.Error}");
            Assert.Equal(payload.Length, r.ByteSize);
            Assert.Equal(expectedSha, r.Sha256);
            var fullPath = Path.Combine(_tempDir, r.StoragePath!.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath));
        });

        // No leftover .part or .meta.json files after successful atomic move
        var projectDir = Path.Combine(_tempDir, "raw", projectId.ToString("N"));
        Assert.Empty(Directory.GetFiles(projectDir, "*.part"));
        Assert.Empty(Directory.GetFiles(projectDir, "*.meta.json"));
    }

    [Fact]
    public async Task TruncatedStream_ThenRangeResume_ResumesFromExactOffsetAndVerifiesSha256()
    {
        var payload = BuildDeterministicPayload(200 * 1024);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var firstHalfLen = 96 * 1024;
        var attempt = 0;

        var handler = new DelegateHandler((req, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                // Return full Content-Length but truncate stream mid-way -> transient error, .part preserved!
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new TruncatedContent(payload, firstHalfLen, payload.Length)
                };
                resp.Headers.ETag = new EntityTagHeaderValue("\"etag-v1\"");
                return Task.FromResult(resp);
            }

            // Attempt 2: verify Range header starts exactly at firstHalfLen
            Assert.NotNull(req.Headers.Range);
            var from = req.Headers.Range!.Ranges.Single().From!.Value;
            Assert.Equal(firstHalfLen, from);

            var remaining = payload[(int)from..];
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(remaining)
            };
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
            partial.Content.Headers.ContentLength = remaining.Length;
            return Task.FromResult(partial);
        });

        var downloader = CreateDownloader(handler);
        var result = await downloader.DownloadToStorageAsync(new StreamingDownloadRequest(
            Uri: new Uri("https://example.test/resume-file.csv"),
            ProjectId: Guid.NewGuid(),
            FetchId: Guid.NewGuid(),
            SourceId: Guid.NewGuid(),
            ExpectedChecksum: $"sha256:{expectedSha}",
            MaxRetries: 3,
            BaseRetryDelayMs: 50));

        Assert.True(result.Success, $"Expected resumed download success, got: {result.Error}");
        Assert.True(result.Resumed);
        Assert.Equal(2, attempt);
        Assert.Equal(payload.Length, result.ByteSize);
        Assert.Equal(expectedSha, result.Sha256);
    }

    [Fact]
    public async Task ServerWithoutRangeSupport_SafelyRestartsFromZero_WithoutCorruption()
    {
        var payload = BuildDeterministicPayload(64 * 1024);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var attempt = 0;

        var handler = new DelegateHandler((_, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new TruncatedContent(payload, 20 * 1024, payload.Length)
                });
            }

            // Ignore Range header and return full 200 OK
            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            full.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(full);
        });

        var downloader = CreateDownloader(handler);
        var result = await downloader.DownloadToStorageAsync(new StreamingDownloadRequest(
            Uri: new Uri("https://example.test/no-range.csv"),
            ProjectId: Guid.NewGuid(),
            FetchId: Guid.NewGuid(),
            SourceId: Guid.NewGuid(),
            ExpectedChecksum: $"sha256:{expectedSha}",
            MaxRetries: 3,
            BaseRetryDelayMs: 50));

        Assert.True(result.Success, $"Expected clean restart success, got: {result.Error}");
        Assert.False(result.Resumed);
        Assert.Equal(payload.Length, result.ByteSize);
        Assert.Equal(expectedSha, result.Sha256);
    }

    [Fact]
    public async Task TerminalServerError_NeverReportsSuccess_AndCreatesNoDestinationFile()
    {
        var handler = new DelegateHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var downloader = CreateDownloader(handler);
        var projectId = Guid.NewGuid();
        var result = await downloader.DownloadToStorageAsync(new StreamingDownloadRequest(
            Uri: new Uri("https://example.test/broken.csv"),
            ProjectId: projectId,
            FetchId: Guid.NewGuid(),
            SourceId: Guid.NewGuid(),
            MaxRetries: 2,
            BaseRetryDelayMs: 50));

        Assert.False(result.Success);
        Assert.Null(result.StoragePath);
        Assert.Equal(500, result.StatusCode);
        var projectDir = Path.Combine(_tempDir, "raw", projectId.ToString("N"));
        Assert.Empty(Directory.GetFiles(projectDir, "*.csv"));
    }

    private StreamingFileDownloader CreateDownloader(HttpMessageHandler handler, int maxConcurrent = 3)
    {
        var factory = new SingleHandlerHttpClientFactory(handler);
        var paths = new TestAppPaths(_tempDir);
        var cfg = Options.Create(new ResearchOptionsConfig { MaxConcurrentDownloads = maxConcurrent });
        return new StreamingFileDownloader(factory, paths, cfg);
    }

    private static byte[] BuildDeterministicPayload(int length)
    {
        var sb = new StringBuilder(length);
        sb.AppendLine("id,name,value");
        var i = 0;
        while (sb.Length < length)
        {
            sb.Append(i++).Append(",item_").Append(i).Append(',').AppendLine((i * 13 % 997).ToString());
        }
        return Encoding.UTF8.GetBytes(sb.ToString())[..length];
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class TruncatedContent(byte[] data, int sendBytes, long advertisedTotal) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(data.AsMemory(0, sendBytes));
            await stream.FlushAsync();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = advertisedTotal;
            return true;
        }
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestAppPaths(string root) : IAppPaths
    {
        public string DataRoot => root;
        public string RawDir => Path.Combine(root, "raw");
        public string UploadsDir => Path.Combine(root, "uploads");
        public string ExportsDir => Path.Combine(root, "exports");
        public string VersionsDir => Path.Combine(root, "versions");
        public string KeysDir => Path.Combine(root, "keys");
        public string LogsDir => Path.Combine(root, "logs");
        public string ConfigFile => Path.Combine(root, "config.json");
        public string InstanceFile => Path.Combine(root, "instance.json");
    }
}
