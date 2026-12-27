using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Localization;

public sealed class JsonStringLocalizerFactory : IStringLocalizerFactory
{
    private const string DefaultFallbackCulture = "en";
    private readonly Assembly _assembly;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _cultureCache = new(StringComparer.OrdinalIgnoreCase);

    public JsonStringLocalizerFactory(Assembly? assembly = null)
    {
        _assembly = assembly ?? typeof(JsonStringLocalizerFactory).Assembly;
    }

    public IStringLocalizer Create(Type resourceSource) =>
        new JsonStringLocalizer(this);

    public IStringLocalizer Create(string baseName, string location) =>
        new JsonStringLocalizer(this);

    public IReadOnlyDictionary<string, string> GetDictionary(string cultureName)
    {
        var normalized = NormalizeCulture(cultureName);
        return _cultureCache.GetOrAdd(normalized, LoadCultureResources);
    }

    public IReadOnlyDictionary<string, string> GetFallbackDictionary() =>
        GetDictionary(DefaultFallbackCulture);

    public static string NormalizeCulture(string cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return "tr";
        }

        var dashIndex = cultureName.IndexOf('-');
        return dashIndex > 0
            ? cultureName[..dashIndex].ToLowerInvariant()
            : cultureName.ToLowerInvariant();
    }

    private IReadOnlyDictionary<string, string> LoadCultureResources(string culture)
    {
        var marker = $".Localization.{culture}.";
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var resourceNames = _assembly.GetManifestResourceNames()
            .Where(name => name.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
                           name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

        foreach (var resourceName in resourceNames)
        {
            using var stream = _assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(stream);
            FlattenJsonElement(doc.RootElement, string.Empty, result);
        }

        return result;
    }

    private static void FlattenJsonElement(JsonElement element, string prefix, Dictionary<string, string> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                    FlattenJsonElement(prop.Value, key, target);
                }
                break;

            case JsonValueKind.String:
                target[prefix] = element.GetString() ?? string.Empty;
                break;

            default:
                target[prefix] = element.ToString();
                break;
        }
    }
}

public sealed class JsonStringLocalizer : IStringLocalizer
{
    private readonly JsonStringLocalizerFactory _factory;

    public JsonStringLocalizer(JsonStringLocalizerFactory factory)
    {
        _factory = factory;
    }

    public LocalizedString this[string name]
    {
        get
        {
            var (value, found) = GetStringInternal(name, CultureInfo.CurrentUICulture);
            return new LocalizedString(name, value ?? name, resourceNotFound: !found);
        }
    }

    public LocalizedString this[string name, params object[] arguments]
    {
        get
        {
            var (value, found) = GetStringInternal(name, CultureInfo.CurrentUICulture);
            var formatted = found && value is not null
                ? string.Format(CultureInfo.CurrentCulture, value, arguments)
                : name;
            return new LocalizedString(name, formatted, resourceNotFound: !found);
        }
    }

    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (includeParentCultures)
        {
            foreach (var kv in _factory.GetFallbackDictionary())
            {
                merged[kv.Key] = kv.Value;
            }
        }

        foreach (var kv in _factory.GetDictionary(CultureInfo.CurrentUICulture.Name))
        {
            merged[kv.Key] = kv.Value;
        }

        return merged.Select(kv => new LocalizedString(kv.Key, kv.Value, resourceNotFound: false));
    }

    private (string? Value, bool Found) GetStringInternal(string name, CultureInfo culture)
    {
        var current = _factory.GetDictionary(culture.Name);
        if (current.TryGetValue(name, out var localized))
        {
            return (localized, true);
        }

        var fallback = _factory.GetFallbackDictionary();
        if (fallback.TryGetValue(name, out var enValue))
        {
            return (enValue, true);
        }

        return (null, false);
    }
}
