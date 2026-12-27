using System.Globalization;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Identity;
using DatasetStudio.Web.Localization;
using DatasetStudio.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace DatasetStudio.Web.Controllers;

public sealed class AccountController : Controller
{
    private readonly UserManager<AppUser> _userManager;
    private readonly SignInManager<AppUser> _signInManager;
    private readonly RoleManager<IdentityRole<Guid>> _roleManager;
    private readonly IAuditLogger _auditLogger;
    private readonly IDatabaseState _databaseState;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public AccountController(
        UserManager<AppUser> userManager,
        SignInManager<AppUser> signInManager,
        RoleManager<IdentityRole<Guid>> roleManager,
        IAuditLogger auditLogger,
        IDatabaseState databaseState,
        IStringLocalizer<SharedResource> localizer)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _roleManager = roleManager;
        _auditLogger = auditLogger;
        _databaseState = databaseState;
        _localizer = localizer;
    }

    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated ?? false)
        {
            return RedirectToAction("Index", "Home");
        }

        ViewBag.HasUsers = _databaseState.IsReady && await _userManager.Users.AsNoTracking().AnyAsync();
        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            ViewBag.HasUsers = true;
            return View(model);
        }

        var identifier = model.EmailOrUsername.Trim();
        var user = await _userManager.FindByEmailAsync(identifier)
            ?? await _userManager.FindByNameAsync(identifier);

        if (user is null)
        {
            ModelState.AddModelError(string.Empty, _localizer["account.login.invalidCredentials"].Value);
            ViewBag.HasUsers = true;
            return View(model);
        }

        var signInResult = await _signInManager.PasswordSignInAsync(
            user,
            model.Password,
            model.RememberMe,
            lockoutOnFailure: true);

        if (signInResult.IsLockedOut)
        {
            ModelState.AddModelError(string.Empty, _localizer["account.login.lockedOut"].Value);
            ViewBag.HasUsers = true;
            return View(model);
        }

        if (!signInResult.Succeeded)
        {
            ModelState.AddModelError(string.Empty, _localizer["account.login.invalidCredentials"].Value);
            ViewBag.HasUsers = true;
            return View(model);
        }

        SetCultureCookie(user.PreferredCulture);
        await TryAuditAsync(user.Id, user.UserName ?? user.Email ?? "user", "Login", ct);

        if (!string.IsNullOrWhiteSpace(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
        {
            return LocalRedirect(model.ReturnUrl);
        }

        return RedirectToAction("Index", "Home");
    }

    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> Register()
    {
        if (User.Identity?.IsAuthenticated ?? false)
        {
            return RedirectToAction("Index", "Home");
        }

        var isFirstUser = _databaseState.IsReady && !await _userManager.Users.AsNoTracking().AnyAsync();
        return View(new RegisterViewModel { IsFirstUser = isFirstUser });
    }

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model, CancellationToken ct)
    {
        var isFirstUser = !await _userManager.Users.AsNoTracking().AnyAsync(ct);
        model.IsFirstUser = isFirstUser;

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        await EnsureRolesExistAsync();

        var preferredCulture = JsonStringLocalizerFactory.NormalizeCulture(CultureInfo.CurrentUICulture.Name);
        if (preferredCulture is not ("tr" or "en"))
        {
            preferredCulture = "tr";
        }

        var user = new AppUser
        {
            UserName = model.Email.Trim(),
            Email = model.Email.Trim(),
            DisplayName = model.DisplayName.Trim(),
            PreferredCulture = preferredCulture,
            CreatedAt = DateTimeOffset.UtcNow
        };

        var createResult = await _userManager.CreateAsync(user, model.Password);
        if (!createResult.Succeeded)
        {
            foreach (var err in createResult.Errors)
            {
                ModelState.AddModelError(string.Empty, err.Description);
            }

            return View(model);
        }

        var assignedRole = isFirstUser ? AppRoles.Admin : AppRoles.User;
        await _userManager.AddToRoleAsync(user, assignedRole);
        await _signInManager.SignInAsync(user, isPersistent: false);

        SetCultureCookie(user.PreferredCulture);
        await TryAuditAsync(user.Id, user.UserName ?? user.Email ?? "user", isFirstUser ? "RegisterAdmin" : "Register", ct);

        TempData["Success"] = _localizer[isFirstUser ? "account.register.adminSuccess" : "account.register.success"].Value;
        return RedirectToAction("Index", "Home");
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is not null)
        {
            await TryAuditAsync(user.Id, user.UserName ?? user.Email ?? "user", "Logout", ct);
        }

        await _signInManager.SignOutAsync();
        return RedirectToAction("Login", "Account");
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Profile()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
        {
            return RedirectToAction("Login");
        }

        var roles = await _userManager.GetRolesAsync(user);
        return View(BuildProfileViewModel(user, roles));
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Profile(ProfileViewModel model, CancellationToken ct)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
        {
            return RedirectToAction("Login");
        }

        ModelState.Remove(nameof(ProfileViewModel.ChangePassword));
        ModelState.Remove("ChangePassword.CurrentPassword");
        ModelState.Remove("ChangePassword.NewPassword");
        ModelState.Remove("ChangePassword.ConfirmNewPassword");

        var roles = await _userManager.GetRolesAsync(user);
        if (!ModelState.IsValid)
        {
            model.Email = user.Email ?? string.Empty;
            model.UserName = user.UserName ?? string.Empty;
            model.Roles = roles.ToList();
            model.CreatedAt = user.CreatedAt;
            return View(model);
        }

        user.DisplayName = model.DisplayName.Trim();
        user.PreferredCulture = model.PreferredCulture is "en" ? "en" : "tr";

        var updateResult = await _userManager.UpdateAsync(user);
        if (!updateResult.Succeeded)
        {
            foreach (var err in updateResult.Errors)
            {
                ModelState.AddModelError(string.Empty, err.Description);
            }

            return View(BuildProfileViewModel(user, roles));
        }

        SetCultureCookie(user.PreferredCulture);
        await TryAuditAsync(user.Id, user.UserName ?? user.Email ?? "user", "UpdateProfile", ct);

        TempData["Success"] = _localizer["account.profile.updated"].Value;
        return RedirectToAction("Profile");
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword([Bind(Prefix = "ChangePassword")] ChangePasswordViewModel model, CancellationToken ct)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
        {
            return RedirectToAction("Login");
        }

        var roles = await _userManager.GetRolesAsync(user);
        if (!ModelState.IsValid)
        {
            var vm = BuildProfileViewModel(user, roles);
            vm.ChangePassword = model;
            return View("Profile", vm);
        }

        var changeResult = await _userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
        if (!changeResult.Succeeded)
        {
            foreach (var err in changeResult.Errors)
            {
                ModelState.AddModelError(string.Empty, err.Description);
            }

            var vm = BuildProfileViewModel(user, roles);
            return View("Profile", vm);
        }

        await _signInManager.RefreshSignInAsync(user);
        await TryAuditAsync(user.Id, user.UserName ?? user.Email ?? "user", "ChangePassword", ct);

        TempData["Success"] = _localizer["account.profile.passwordChanged"].Value;
        return RedirectToAction("Profile");
    }

    private static ProfileViewModel BuildProfileViewModel(AppUser user, IList<string> roles) => new()
    {
        DisplayName = user.DisplayName,
        Email = user.Email ?? string.Empty,
        UserName = user.UserName ?? string.Empty,
        PreferredCulture = user.PreferredCulture,
        Roles = roles.ToList(),
        CreatedAt = user.CreatedAt
    };

    private async Task EnsureRolesExistAsync()
    {
        foreach (var role in new[] { AppRoles.Admin, AppRoles.User })
        {
            if (!await _roleManager.RoleExistsAsync(role))
            {
                await _roleManager.CreateAsync(new IdentityRole<Guid>(role));
            }
        }
    }

    private void SetCultureCookie(string culture)
    {
        var normalized = culture is "en" ? "en" : "tr";
        Response.Cookies.Append(
            CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(normalized)),
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                IsEssential = true,
                HttpOnly = false,
                SameSite = SameSiteMode.Lax
            });
    }

    private async Task TryAuditAsync(Guid userId, string userName, string action, CancellationToken ct)
    {
        if (!_databaseState.IsReady)
        {
            return;
        }

        try
        {
            await _auditLogger.LogAsActorAsync(userId, userName, isSystem: false, action, "User", userId.ToString(), ct: ct);
        }
        catch
        {
            // Do not break auth flow if audit write fails.
        }
    }
}
