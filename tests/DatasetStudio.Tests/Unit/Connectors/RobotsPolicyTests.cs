using System.Net;
using System.Text;
using DatasetStudio.Infrastructure.Connectors;

namespace DatasetStudio.Tests.Unit.Connectors;

public sealed class RobotsPolicyTests
{
    [Fact]
    public async Task IsAllowedAsync_RespectsWildcardAndSpecificAgentAndCaching()
    {
        const string robots = """
            # Sample robots.txt
            User-agent: *
            Disallow: /private/
            Allow: /private/public-page

            User-agent: DatasetStudio
            Disallow: /ds-blocked/
            """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(robots, Encoding.UTF8, "text/plain")
        });

        var policy = new RobotsPolicy(new SingleClientFactory(handler));

        // Specific DatasetStudio group overrides *
        Assert.False(await policy.IsAllowedAsync(new Uri("https://example.com/ds-blocked/file")));
        Assert.True(await policy.IsAllowedAsync(new Uri("https://example.com/private/secret")));

        // Another agent falls back to *
        Assert.False(await policy.IsAllowedAsync(new Uri("https://example.com/private/secret"), "OtherBot"));
        Assert.True(await policy.IsAllowedAsync(new Uri("https://example.com/private/public-page"), "OtherBot"));
        Assert.True(await policy.IsAllowedAsync(new Uri("https://example.com/allowed"), "OtherBot"));

        // Cached per host: only 1 HTTP call
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task IsAllowedAsync_On404OrError_AllowsAccess()
    {
        var handler404 = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var policy404 = new RobotsPolicy(new SingleClientFactory(handler404));
        Assert.True(await policy404.IsAllowedAsync(new Uri("https://missing.example.com/any")));

        var handlerErr = new StubHttpMessageHandler(_ => throw new HttpRequestException("Network down"));
        var policyErr = new RobotsPolicy(new SingleClientFactory(handlerErr));
        Assert.True(await policyErr.IsAllowedAsync(new Uri("https://down.example.com/any")));
    }

    [Fact]
    public async Task IsAllowedAsync_WildcardDisallowPattern_Works()
    {
        const string robots = """
            User-agent: *
            Disallow: /search?
            Disallow: /*.pdf$
            """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(robots, Encoding.UTF8, "text/plain")
        });

        var policy = new RobotsPolicy(new SingleClientFactory(handler));
        Assert.False(await policy.IsAllowedAsync(new Uri("https://example.com/search?q=test")));
        Assert.False(await policy.IsAllowedAsync(new Uri("https://example.com/files/report.pdf")));
        Assert.True(await policy.IsAllowedAsync(new Uri("https://example.com/files/report.pdf.html")));
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int CallCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public SingleClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }
}
