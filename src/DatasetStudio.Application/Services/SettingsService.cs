using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Services;

public sealed class SettingsService : ISettingsService
{
    public const string KeyDefaultMaxSources = "Research:DefaultMaxSources";
    public const string KeyDefaultMaxDepth = "Research:DefaultMaxDepth";
    public const string KeyDefaultParallelism = "Research:DefaultParallelism";
    public const string KeyDefaultRequestDelayMs = "Research:DefaultRequestDelayMs";
    public const string KeyDefaultRespectRobotsTxt = "Research:DefaultRespectRobotsTxt";
    public const string KeyDefaultUseAiExtraction = "Research:DefaultUseAiExtraction";
    public const string KeyResumeInterruptedJobs = "Research:ResumeInterruptedJobs";
    public const string KeyGeminiModel = "Research:GeminiModel";
    public const string KeyTheme = "Ui:Theme";

    private readonly ICredentialStore _credentials;
    private readonly ISettingsStore _settings;
    private readonly IAiExtractionProvider _gemini;
    private readonly IEnumerable<ISearchProvider> _searchProviders;
    private readonly IScrapeProvider _firecrawl;
    private readonly IKaggleKeyTester? _kaggleTester;
    private readonly ICurrentUser _currentUser;
    private readonly IAuditLogger _audit;

    public SettingsService(
        ICredentialStore credentials,
        ISettingsStore settings,
        IAiExtractionProvider gemini,
        IEnumerable<ISearchProvider> searchProviders,
        IScrapeProvider firecrawl,
        ICurrentUser currentUser,
        IAuditLogger audit,
        IKaggleKeyTester? kaggleTester = null)
    {
        _credentials = credentials;
        _settings = settings;
        _gemini = gemini;
        _searchProviders = searchProviders;
        _firecrawl = firecrawl;
        _currentUser = currentUser;
        _audit = audit;
        _kaggleTester = kaggleTester;
    }

    public async Task<Result<IReadOnlyList<ProviderCredentialStatus>>> GetProviderStatusesAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<ProviderCredentialStatus>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var statuses = await _credentials.GetStatusAsync(userResult.Value, ct);
        return Result<IReadOnlyList<ProviderCredentialStatus>>.Success(statuses);
    }

    public async Task<Result> SaveProviderKeyAsync(ProviderKind provider, string plainKey, CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var cleaned = plainKey.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(cleaned))
            return Result.Validation(["API key cannot be empty."]);

        await _credentials.SetKeyAsync(userResult.Value, provider, cleaned, ct);
        await _audit.LogAsync("settings.api_key_saved", "ProviderCredential", provider.ToString(), details: new { provider = provider.ToString() }, ct: ct);
        return Result.Success();
    }

    public async Task<Result> RemoveProviderKeyAsync(ProviderKind provider, CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        await _credentials.RemoveKeyAsync(userResult.Value, provider, ct);
        await _audit.LogAsync("settings.api_key_removed", "ProviderCredential", provider.ToString(), details: new { provider = provider.ToString() }, ct: ct);
        return Result.Success();
    }

    public async Task<Result<(bool Ok, string? Error)>> TestProviderAsync(
        ProviderKind provider,
        string? candidateKey = null,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<(bool, string?)>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var key = string.IsNullOrWhiteSpace(candidateKey)
            ? await _credentials.GetKeyAsync(userResult.Value, provider, ct)
            : candidateKey.Trim();

        if (string.IsNullOrWhiteSpace(key))
            return Result<(bool, string?)>.Failure(ErrorCodes.ProviderNotConfigured, $"No API key configured for {provider}.");

        var testResult = provider switch
        {
            ProviderKind.Gemini => await _gemini.TestKeyAsync(key, ct),
            ProviderKind.Firecrawl => await _firecrawl.TestKeyAsync(key, ct),
            ProviderKind.Tavily => await TestTavilyAsync(key, ct),
            ProviderKind.Kaggle => _kaggleTester is not null
                ? await _kaggleTester.TestKeyAsync(key, ct)
                : (Ok: false, Error: "Kaggle provider is not registered."),
            _ => (Ok: false, Error: $"Unsupported provider: {provider}")
        };

        return Result<(bool, string?)>.Success(testResult);
    }

    public async Task<Result<ResearchDefaultsDto>> GetDefaultsAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<ResearchDefaultsDto>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var userId = userResult.Value;
        var global = await _settings.GetAllAsync(null, ct);
        var user = await _settings.GetAllAsync(userId, ct);

        string? Get(string key) => user.TryGetValue(key, out var uv) ? uv : (global.TryGetValue(key, out var gv) ? gv : null);

        var dto = new ResearchDefaultsDto(
            ParseInt(Get(KeyDefaultMaxSources), 200),
            ParseInt(Get(KeyDefaultMaxDepth), 1),
            ParseInt(Get(KeyDefaultParallelism), 3),
            ParseInt(Get(KeyDefaultRequestDelayMs), 500),
            ParseBool(Get(KeyDefaultRespectRobotsTxt), true),
            ParseBool(Get(KeyDefaultUseAiExtraction), true),
            ParseBool(global.TryGetValue(KeyResumeInterruptedJobs, out var r) ? r : null, true),
            Get(KeyGeminiModel) ?? "gemini-3.5-flash-lite");

        return Result<ResearchDefaultsDto>.Success(dto);
    }

    public async Task<Result> SaveDefaultsAsync(ResearchDefaultsDto defaults, CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var userId = userResult.Value;
        await _settings.SetAsync(KeyDefaultMaxSources, Math.Clamp(defaults.DefaultMaxSources, 1, 5000).ToString(), userId, ct);
        await _settings.SetAsync(KeyDefaultMaxDepth, Math.Clamp(defaults.DefaultMaxDepth, 0, 5).ToString(), userId, ct);
        await _settings.SetAsync(KeyDefaultParallelism, Math.Clamp(defaults.DefaultParallelism, 1, 16).ToString(), userId, ct);
        await _settings.SetAsync(KeyDefaultRequestDelayMs, Math.Clamp(defaults.DefaultRequestDelayMs, 0, 60000).ToString(), userId, ct);
        await _settings.SetAsync(KeyDefaultRespectRobotsTxt, defaults.DefaultRespectRobotsTxt.ToString().ToLowerInvariant(), userId, ct);
        await _settings.SetAsync(KeyDefaultUseAiExtraction, defaults.DefaultUseAiExtraction.ToString().ToLowerInvariant(), userId, ct);
        var normalizedModel = string.IsNullOrWhiteSpace(defaults.GeminiModel) ? "gemini-3.5-flash-lite" : defaults.GeminiModel.Trim();
        await _settings.SetAsync(KeyGeminiModel, normalizedModel, userId, ct);

        if (_currentUser.IsAdmin)
        {
            await _settings.SetAsync(KeyGeminiModel, normalizedModel, null, ct);
            await _settings.SetAsync(KeyResumeInterruptedJobs, defaults.ResumeInterruptedJobs.ToString().ToLowerInvariant(), null, ct);
        }

        await _audit.LogAsync("settings.defaults_saved", "AppSetting", userId.ToString(), ct: ct);
        return Result.Success();
    }

    public async Task<Result<string>> GetThemeAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<string>.Success("light");

        var theme = await _settings.GetAsync(KeyTheme, userResult.Value, ct);
        return Result<string>.Success(string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light");
    }

    public async Task<Result> SaveThemeAsync(string theme, CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var normalized = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";
        await _settings.SetAsync(KeyTheme, normalized, userResult.Value, ct);
        return Result.Success();
    }

    private async Task<(bool Ok, string? Error)> TestTavilyAsync(string key, CancellationToken ct)
    {
        var tavily = _searchProviders.FirstOrDefault(p => p.Kind == ProviderKind.Tavily);
        if (tavily is null)
            return (false, "Tavily search provider is not registered.");
        return await tavily.TestKeyAsync(key, ct);
    }

    private static int ParseInt(string? raw, int fallback)
        => int.TryParse(raw, out var val) ? val : fallback;

    private static bool ParseBool(string? raw, bool fallback)
        => bool.TryParse(raw, out var val) ? val : fallback;
}
