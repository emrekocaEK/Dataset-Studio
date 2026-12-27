using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Infrastructure.Connectors;

public sealed class RobotsPolicy : IRobotsPolicy
{
    public const string HttpClientName = "DatasetStudio.Robots";
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeSpan _cacheTtl;
    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public RobotsPolicy(IHttpClientFactory httpClientFactory)
        : this(httpClientFactory, DefaultCacheTtl, null)
    {
    }

    internal RobotsPolicy(IHttpClientFactory httpClientFactory, TimeSpan cacheTtl, Func<DateTimeOffset>? now = null)
    {
        _httpClientFactory = httpClientFactory;
        _cacheTtl = cacheTtl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<bool> IsAllowedAsync(Uri uri, string userAgent = "DatasetStudio", CancellationToken ct = default)
    {
        if (uri is null || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return true;

        var hostKey = $"{uri.Scheme.ToLowerInvariant()}://{uri.Authority.ToLowerInvariant()}";
        var now = _now();

        if (!_cache.TryGetValue(hostKey, out var entry) || entry.ExpiresAt <= now)
        {
            var rules = await FetchRulesAsync(hostKey, userAgent, ct);
            entry = new CacheEntry(rules, now.Add(_cacheTtl));
            _cache[hostKey] = entry;
        }

        var pathAndQuery = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
        return entry.Rules.IsAllowed(pathAndQuery, userAgent);
    }

    private async Task<RobotsRules> FetchRulesAsync(string hostKey, string userAgent, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{hostKey}/robots.txt");
            request.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? "DatasetStudio/1.0" : userAgent);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            if (!response.IsSuccessStatusCode)
                return RobotsRules.AllowAll;

            var body = await response.Content.ReadAsStringAsync(ct);
            return RobotsRules.Parse(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return RobotsRules.AllowAll;
        }
    }

    private sealed record CacheEntry(RobotsRules Rules, DateTimeOffset ExpiresAt);

    internal sealed class RobotsRules
    {
        public static readonly RobotsRules AllowAll = new([]);

        private readonly List<RuleGroup> _groups;

        private RobotsRules(List<RuleGroup> groups)
        {
            _groups = groups;
        }

        public static RobotsRules Parse(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return AllowAll;

            var groups = new List<RuleGroup>();
            RuleGroup? current = null;
            var sawDirectiveInGroup = false;

            using var reader = new StringReader(content);
            string? rawLine;
            while ((rawLine = reader.ReadLine()) is not null)
            {
                var commentIdx = rawLine.IndexOf('#');
                var line = (commentIdx >= 0 ? rawLine[..commentIdx] : rawLine).Trim();
                if (string.IsNullOrEmpty(line))
                    continue;

                var colonIdx = line.IndexOf(':');
                if (colonIdx <= 0)
                    continue;

                var field = line[..colonIdx].Trim().ToLowerInvariant();
                var value = line[(colonIdx + 1)..].Trim();

                if (field == "user-agent")
                {
                    if (current is null || sawDirectiveInGroup)
                    {
                        current = new RuleGroup();
                        groups.Add(current);
                        sawDirectiveInGroup = false;
                    }
                    if (!string.IsNullOrEmpty(value))
                    {
                        current.UserAgents.Add(value.ToLowerInvariant());
                    }
                }
                else if (field is "disallow" or "allow")
                {
                    if (current is null)
                        continue;

                    sawDirectiveInGroup = true;
                    if (!string.IsNullOrEmpty(value))
                    {
                        current.Rules.Add(new PathRule(value, field == "allow"));
                    }
                }
            }

            return new RobotsRules(groups);
        }

        public bool IsAllowed(string path, string userAgent)
        {
            if (_groups.Count == 0)
                return true;

            var ua = (userAgent ?? string.Empty).Trim().ToLowerInvariant();
            var productToken = ua.Split('/', 2)[0];

            var matchingRules = new List<PathRule>();
            var matchedSpecific = false;

            foreach (var group in _groups)
            {
                if (group.UserAgents.Any(g => g != "*" &&
                    (productToken.Equals(g, StringComparison.OrdinalIgnoreCase) ||
                     ua.StartsWith(g, StringComparison.OrdinalIgnoreCase) ||
                     productToken.StartsWith(g, StringComparison.OrdinalIgnoreCase))))
                {
                    matchingRules.AddRange(group.Rules);
                    matchedSpecific = true;
                }
            }

            if (!matchedSpecific)
            {
                foreach (var group in _groups)
                {
                    if (group.UserAgents.Contains("*"))
                    {
                        matchingRules.AddRange(group.Rules);
                    }
                }
            }

            if (matchingRules.Count == 0)
                return true;

            PathRule? best = null;
            var bestLen = -1;

            foreach (var rule in matchingRules)
            {
                if (rule.Matches(path, out var matchLen))
                {
                    if (matchLen > bestLen || (matchLen == bestLen && rule.Allow))
                    {
                        bestLen = matchLen;
                        best = rule;
                    }
                }
            }

            return best is null || best.Allow;
        }
    }

    private sealed class RuleGroup
    {
        public List<string> UserAgents { get; } = [];
        public List<PathRule> Rules { get; } = [];
    }

    private sealed class PathRule
    {
        private readonly string _pattern;
        private readonly Regex? _regex;
        public bool Allow { get; }

        public PathRule(string pattern, bool allow)
        {
            _pattern = pattern;
            Allow = allow;

            if (pattern.Contains('*') || pattern.EndsWith('$'))
            {
                var regexStr = "^" + Regex.Escape(pattern)
                    .Replace("\\*", ".*")
                    .Replace("\\$", "$");
                _regex = new Regex(regexStr, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
        }

        public bool Matches(string path, out int matchLength)
        {
            matchLength = _pattern.Length;
            if (_regex is not null)
            {
                try
                {
                    return _regex.IsMatch(path);
                }
                catch (RegexMatchTimeoutException)
                {
                    return false;
                }
            }

            return path.StartsWith(_pattern, StringComparison.Ordinal);
        }
    }
}
