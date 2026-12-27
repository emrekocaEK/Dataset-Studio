using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Infrastructure.Connectors;

public sealed class UrlNormalizer : IUrlNormalizer
{
    public bool TryNormalize(string rawUrl, out string normalizedUrl, out string domain)
    {
        normalizedUrl = string.Empty;
        domain = string.Empty;

        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        var host = uri.Host.ToLowerInvariant();
        var builder = new UriBuilder(uri)
        {
            Scheme = scheme,
            Host = host,
            Fragment = string.Empty
        };

        if ((scheme == "http" && builder.Port == 80) ||
            (scheme == "https" && builder.Port == 443))
        {
            builder.Port = -1;
        }

        if (string.IsNullOrEmpty(builder.Path))
        {
            builder.Path = "/";
        }

        normalizedUrl = builder.Uri.AbsoluteUri;
        domain = host;
        return true;
    }

    public string ResolveAbsolute(Uri baseUri, string relativeOrAbsolute)
    {
        if (baseUri is null || string.IsNullOrWhiteSpace(relativeOrAbsolute))
            return string.Empty;

        var trimmed = relativeOrAbsolute.Trim();
        if (!Uri.TryCreate(baseUri, trimmed, out var resolved))
            return string.Empty;

        return TryNormalize(resolved.AbsoluteUri, out var normalized, out _)
            ? normalized
            : string.Empty;
    }
}
