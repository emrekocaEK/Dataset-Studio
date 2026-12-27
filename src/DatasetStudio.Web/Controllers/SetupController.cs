using DatasetStudio.Application.Abstractions;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Npgsql;

namespace DatasetStudio.Web.Controllers;

[AllowAnonymous]
public sealed class SetupController : Controller
{
    private readonly IConnectionStringProvider _connectionStringProvider;
    private readonly IDatabaseState _databaseState;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public SetupController(
        IConnectionStringProvider connectionStringProvider,
        IDatabaseState databaseState,
        IStringLocalizer<SharedResource> localizer)
    {
        _connectionStringProvider = connectionStringProvider;
        _databaseState = databaseState;
        _localizer = localizer;
    }

    [HttpGet]
    public IActionResult Database()
    {
        var model = new DatabaseSetupViewModel
        {
            CurrentError = _databaseState.IsReady ? null : _databaseState.LastError,
            ConfigSource = _connectionStringProvider.Source,
            IsConnected = _databaseState.IsReady
        };

        if (!string.IsNullOrWhiteSpace(_connectionStringProvider.Current))
        {
            try
            {
                var parsed = new NpgsqlConnectionStringBuilder(_connectionStringProvider.Current);
                if (!string.IsNullOrWhiteSpace(parsed.Host)) model.Host = parsed.Host;
                if (parsed.Port > 0) model.Port = parsed.Port;
                if (!string.IsNullOrWhiteSpace(parsed.Database)) model.Database = parsed.Database;
                if (!string.IsNullOrWhiteSpace(parsed.Username)) model.Username = parsed.Username;
                model.SslMode = parsed.SslMode.ToString();
            }
            catch
            {
                // Leave defaults intact if existing string is malformed.
            }
        }

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TestConnection([FromBody] DatabaseSetupViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new
            {
                ok = false,
                databaseMissing = false,
                message = _localizer["account.validation.required"].Value
            });
        }

        var connStr = model.BuildConnectionString();
        var (ok, error, dbMissing) = await _connectionStringProvider.TestAsync(connStr, ct);

        if (ok && !dbMissing)
        {
            return Ok(new
            {
                ok = true,
                databaseMissing = false,
                message = _localizer["setup.testSuccess"].Value
            });
        }

        if (dbMissing)
        {
            return Ok(new
            {
                ok = true,
                databaseMissing = true,
                message = _localizer["setup.testDatabaseMissing"].Value
            });
        }

        var friendly = ClassifyConnectionError(error);
        return Ok(new
        {
            ok = false,
            databaseMissing = false,
            message = friendly,
            detail = error
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Database(DatabaseSetupViewModel model, CancellationToken ct)
    {
        model.ConfigSource = _connectionStringProvider.Source;
        model.IsConnected = _databaseState.IsReady;

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        try
        {
            var connStr = model.BuildConnectionString();
            await _connectionStringProvider.SaveAsync(connStr, ct);
            var initialized = await _databaseState.ReinitializeAsync(ct);

            if (initialized)
            {
                TempData["Success"] = _localizer["setup.saveSuccess"].Value;
                return RedirectToAction("Index", "Home");
            }

            model.CurrentError = _databaseState.LastError ?? _localizer["setup.saveFailed"].Value;
            ModelState.AddModelError(string.Empty, ClassifyConnectionError(_databaseState.LastError));
            return View(model);
        }
        catch (Exception ex)
        {
            model.CurrentError = ex.Message;
            ModelState.AddModelError(string.Empty, ClassifyConnectionError(ex.Message));
            return View(model);
        }
    }

    private string ClassifyConnectionError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return _localizer["setup.saveFailed"].Value;
        }

        var lower = error.ToLowerInvariant();
        if (lower.Contains("28p01") || lower.Contains("password authentication") || lower.Contains("auth"))
        {
            return _localizer["setup.testAuthFailed"].Value;
        }

        if (lower.Contains("refused") || lower.Contains("no such host") || lower.Contains("unreachable") ||
            lower.Contains("failed to connect") || lower.Contains("timeout") || lower.Contains("timed out"))
        {
            return _localizer["setup.testHostUnreachable"].Value;
        }

        return _localizer["setup.testGenericError", error].Value;
    }
}
