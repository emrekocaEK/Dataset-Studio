using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Npgsql;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class SettingsController : Controller
{
    private readonly ISettingsService _settingsService;
    private readonly IHistoryService _historyService;
    private readonly IConnectionStringProvider _connectionStringProvider;
    private readonly IDatabaseState _databaseState;
    private readonly IAppPaths _appPaths;
    private readonly ICurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public SettingsController(
        ISettingsService settingsService,
        IHistoryService historyService,
        IConnectionStringProvider connectionStringProvider,
        IDatabaseState databaseState,
        IAppPaths appPaths,
        ICurrentUser currentUser,
        IStringLocalizer<SharedResource> localizer)
    {
        _settingsService = settingsService;
        _historyService = historyService;
        _connectionStringProvider = connectionStringProvider;
        _databaseState = databaseState;
        _appPaths = appPaths;
        _currentUser = currentUser;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var model = new SettingsIndexViewModel
        {
            IsAdmin = _currentUser.IsAdmin,
            DataRoot = _appPaths.DataRoot,
            Connection = BuildConnectionSummary()
        };

        var statusesResult = await _settingsService.GetProviderStatusesAsync(ct);
        if (statusesResult.IsSuccess && statusesResult.Value is not null)
        {
            model.Providers = statusesResult.Value;
        }
        else if (statusesResult.IsFailure)
        {
            model.ErrorMessage = statusesResult.ErrorMessage ?? _localizer["settings.error.loadFailed"].Value;
        }

        var defaultsResult = await _settingsService.GetDefaultsAsync(ct);
        if (defaultsResult.IsSuccess && defaultsResult.Value is not null)
        {
            model.Defaults = defaultsResult.Value;
        }

        var themeResult = await _settingsService.GetThemeAsync(ct);
        if (themeResult.IsSuccess && !string.IsNullOrWhiteSpace(themeResult.Value))
        {
            model.Theme = themeResult.Value;
        }

        var usageResult = await _historyService.GetApiUsageAsync(30, ct);
        if (usageResult.IsSuccess)
        {
            model.ApiUsage30d = usageResult.Value.Summary;
        }

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveProviderKey([FromBody] SaveProviderKeyRequest request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ApiKey))
        {
            return BadRequest(new { ok = false, message = _localizer["settings.provider.emptyKey"].Value });
        }

        var result = await _settingsService.SaveProviderKeyAsync(request.Provider, request.ApiKey, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["settings.error.requestFailed"].Value
            });
        }

        var status = await GetSingleProviderStatusAsync(request.Provider, ct);
        return Ok(new { ok = true, status });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveProviderKey([FromBody] RemoveProviderKeyRequest request, CancellationToken ct)
    {
        if (request is null)
        {
            return BadRequest(new { ok = false, message = _localizer["settings.error.requestFailed"].Value });
        }

        var result = await _settingsService.RemoveProviderKeyAsync(request.Provider, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["settings.error.requestFailed"].Value
            });
        }

        var status = await GetSingleProviderStatusAsync(request.Provider, ct);
        return Ok(new { ok = true, status });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TestProvider([FromBody] TestProviderRequest request, CancellationToken ct)
    {
        if (request is null)
        {
            return BadRequest(new { ok = false, error = _localizer["settings.error.requestFailed"].Value });
        }

        var result = await _settingsService.TestProviderAsync(request.Provider, request.CandidateKey, ct);
        if (result.IsFailure)
        {
            return Ok(new
            {
                ok = false,
                error = result.ErrorMessage ?? _localizer["settings.error.requestFailed"].Value
            });
        }

        return Ok(new { ok = result.Value.Ok, error = result.Value.Error });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveDefaults([FromBody] ResearchDefaultsDto defaults, CancellationToken ct)
    {
        if (defaults is null)
        {
            return BadRequest(new { ok = false, message = _localizer["settings.error.requestFailed"].Value });
        }

        var result = await _settingsService.SaveDefaultsAsync(defaults, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["settings.error.requestFailed"].Value
            });
        }

        return Ok(new { ok = true, message = _localizer["settings.defaults.savedToast"].Value });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveTheme([FromBody] SaveThemeRequest request, CancellationToken ct)
    {
        if (request is null)
        {
            return BadRequest(new { ok = false, message = _localizer["settings.error.requestFailed"].Value });
        }

        var normalized = string.Equals(request.Theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";
        var result = await _settingsService.SaveThemeAsync(normalized, ct);
        if (result.IsFailure)
        {
            return BadRequest(new
            {
                ok = false,
                message = result.ErrorMessage ?? _localizer["settings.error.requestFailed"].Value
            });
        }

        return Ok(new { ok = true, theme = normalized });
    }

    private async Task<ProviderCredentialStatus?> GetSingleProviderStatusAsync(ProviderKind provider, CancellationToken ct)
    {
        var statusesResult = await _settingsService.GetProviderStatusesAsync(ct);
        return statusesResult.IsSuccess
            ? statusesResult.Value?.FirstOrDefault(s => s.Provider == provider)
            : null;
    }

    private ConnectionSummaryViewModel BuildConnectionSummary()
    {
        var summary = new ConnectionSummaryViewModel
        {
            Source = _connectionStringProvider.Source,
            IsReady = _databaseState.IsReady,
            LastError = _databaseState.IsReady ? null : _databaseState.LastError
        };

        var current = _connectionStringProvider.Current;
        if (string.IsNullOrWhiteSpace(current))
        {
            return summary;
        }

        try
        {
            // Never copy or return builder.Password.
            var builder = new NpgsqlConnectionStringBuilder(current);
            summary.Host = builder.Host;
            summary.Port = builder.Port > 0 ? builder.Port : null;
            summary.Database = builder.Database;
            summary.Username = builder.Username;
            summary.SslMode = builder.SslMode.ToString();
        }
        catch
        {
            // Leave metadata fields null if the connection string cannot be parsed.
        }

        return summary;
    }
}
