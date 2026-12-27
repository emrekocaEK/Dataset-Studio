using System.Diagnostics;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.Models;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

[Authorize]
public sealed class HomeController : Controller
{
    private readonly IDashboardService _dashboardService;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public HomeController(IDashboardService dashboardService, IStringLocalizer<SharedResource> localizer)
    {
        _dashboardService = dashboardService;
        _localizer = localizer;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var result = await _dashboardService.GetDashboardAsync(ct);
        var model = result.IsSuccess
            ? new DashboardViewModel { Data = result.Value }
            : new DashboardViewModel { ErrorMessage = result.ErrorMessage ?? _localizer["dashboard.loadError"].Value };

        return View(model);
    }

    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
