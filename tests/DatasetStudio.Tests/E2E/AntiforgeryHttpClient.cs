using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;

namespace DatasetStudio.Tests.E2E;

public sealed partial class AntiforgeryHttpClient : IDisposable
{
    public CookieContainer Cookies { get; } = new();
    public HttpClient Client { get; }
    public Uri BaseAddress => Client.BaseAddress!;

    public AntiforgeryHttpClient(WebApplicationFactory<Web.Program> factory)
    {
        var cookieHandler = new CookieContainerHandler(Cookies);
        Client = factory.CreateDefaultClient(cookieHandler);
        Client.Timeout = TimeSpan.FromSeconds(60);
    }

    public string GetCookieHeader() => Cookies.GetCookieHeader(BaseAddress);

    public Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct = default) =>
        Client.GetAsync(url, ct);

    public async Task<HttpResponseMessage> GetFollowingRedirectsAsync(string url, int maxHops = 10, CancellationToken ct = default)
    {
        var current = url;
        for (var i = 0; i <= maxHops; i++)
        {
            var resp = await Client.GetAsync(current, ct);
            if (IsRedirect(resp.StatusCode) && resp.Headers.Location is not null)
            {
                current = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location.PathAndQuery
                    : resp.Headers.Location.ToString();
                if (!current.StartsWith('/'))
                    current = "/" + current;
                resp.Dispose();
                continue;
            }

            return resp;
        }

        throw new InvalidOperationException($"Too many redirects while requesting {url}.");
    }

    public async Task<string> FetchAntiforgeryTokenAsync(string pageUrl, CancellationToken ct = default)
    {
        using var resp = await GetFollowingRedirectsAsync(pageUrl, ct: ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Fetching antiforgery token from {pageUrl} returned HTTP {(int)resp.StatusCode}.");
        }

        var html = await resp.Content.ReadAsStringAsync(ct);
        var match = AntiforgeryInputRegex().Match(html);
        if (!match.Success)
        {
            throw new InvalidOperationException(
                $"Could not find __RequestVerificationToken on {pageUrl} (status={(int)resp.StatusCode}).");
        }

        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    public async Task<HttpResponseMessage> PostFormAsync(
        string tokenPageUrl,
        string postUrl,
        IEnumerable<KeyValuePair<string, string>> fields,
        bool ajax = false,
        CancellationToken ct = default)
    {
        var token = await FetchAntiforgeryTokenAsync(tokenPageUrl, ct);
        var allFields = new List<KeyValuePair<string, string>>(fields)
        {
            new("__RequestVerificationToken", token)
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, postUrl)
        {
            Content = new FormUrlEncodedContent(allFields)
        };
        if (ajax)
        {
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        return await Client.SendAsync(req, ct);
    }

    public async Task<HttpResponseMessage> PostJsonAsync(
        string tokenPageUrl,
        string postUrl,
        object payload,
        CancellationToken ct = default)
    {
        var token = await FetchAntiforgeryTokenAsync(tokenPageUrl, ct);
        var json = JsonSerializer.Serialize(payload);

        using var req = new HttpRequestMessage(HttpMethod.Post, postUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-CSRF-TOKEN", token);
        req.Headers.Add("X-Requested-With", "XMLHttpRequest");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await Client.SendAsync(req, ct);
    }

    public async Task<HttpResponseMessage> PatchJsonAsync(
        string tokenPageUrl,
        string patchUrl,
        object payload,
        CancellationToken ct = default)
    {
        var token = await FetchAntiforgeryTokenAsync(tokenPageUrl, ct);
        var json = JsonSerializer.Serialize(payload);

        using var req = new HttpRequestMessage(HttpMethod.Patch, patchUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-CSRF-TOKEN", token);
        req.Headers.Add("X-Requested-With", "XMLHttpRequest");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await Client.SendAsync(req, ct);
    }

    public async Task<HttpResponseMessage> PostMultipartAsync(
        string tokenPageUrl,
        string postUrl,
        MultipartFormDataContent content,
        bool ajax = true,
        CancellationToken ct = default)
    {
        var token = await FetchAntiforgeryTokenAsync(tokenPageUrl, ct);
        content.Add(new StringContent(token), "__RequestVerificationToken");

        using var req = new HttpRequestMessage(HttpMethod.Post, postUrl)
        {
            Content = content
        };
        if (ajax)
        {
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        return await Client.SendAsync(req, ct);
    }

    public static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    public void Dispose() => Client.Dispose();

    [GeneratedRegex("""name="__RequestVerificationToken"[^>]*value="([^"]+)" """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex AntiforgeryInputRegex();
}
