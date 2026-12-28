using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Infrastructure.Connectors;

public static class CrawlLinkFilter
{
    private static readonly string[] BlockedSegments =
    [
        "/login", "/signin", "/sign-in", "/signup", "/sign-up", "/register", "/logout",
        "/account", "/settings", "/profile", "/cart", "/checkout", "/pricing", "/billing",
        "/privacy", "/terms", "/cookie", "/cookies", "/legal", "/contact", "/about",
        "/help", "/faq", "/support", "/careers", "/jobs", "/press",
        "/pull/", "/pulls", "/issues", "/issue/", "/releases", "/actions", "/commits",
        "/commit/", "/stargazers", "/watchers", "/forks", "/blame/", "/network", "/pulse",
        "/security", "/wiki", "/discussions", "/projects", "/share", "/auth/"
    ];

    private static readonly string[] BlockedExtensions =
    [
        ".css", ".js", ".mjs", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".ico",
        ".woff", ".woff2", ".ttf", ".eot", ".mp4", ".mp3", ".avi", ".mov", ".wasm", ".map"
    ];

    private static readonly string[] DirectDataExtensions =
    [
        ".parquet", ".csv", ".tsv", ".jsonl", ".ndjson", ".json", ".xlsx", ".zip"
    ];

    public static bool ShouldFollow(Uri parentUri, Uri candidateUri, ResearchOptions options)
    {
        if (candidateUri.Scheme != Uri.UriSchemeHttp && candidateUri.Scheme != Uri.UriSchemeHttps)
            return false;

        var path = candidateUri.AbsolutePath.ToLowerInvariant();
        if (BlockedExtensions.Any(ext => path.EndsWith(ext, StringComparison.Ordinal)))
            return false;

        if (BlockedSegments.Any(seg => path.Contains(seg, StringComparison.Ordinal)))
            return false;

        // Block GitHub /tree/ navigation browsing pages when not pointing to a data file
        if (candidateUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            path.Contains("/tree/", StringComparison.Ordinal) &&
            !DirectDataExtensions.Any(ext => path.EndsWith(ext, StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }

    public static bool IsDirectDataUrl(Uri uri)
    {
        var path = uri.AbsolutePath.ToLowerInvariant();
        return DirectDataExtensions.Any(ext => path.EndsWith(ext, StringComparison.Ordinal));
    }
}
