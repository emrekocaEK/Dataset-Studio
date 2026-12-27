using DatasetStudio.Application.Abstractions;
using DatasetStudio.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DatasetStudio.Web.Middleware;

public sealed class FirstRunMiddleware
{
    private static readonly string[] SkipPrefixes =
    [
        "/account",
        "/setup",
        "/culture",
        "/health",
        "/lib",
        "/css",
        "/js",
        "/images",
        "/favicon",
        "/_framework",
        "/hubs"
    ];

    private readonly RequestDelegate _next;
    private readonly ILogger<FirstRunMiddleware> _logger;

    public FirstRunMiddleware(RequestDelegate next, ILogger<FirstRunMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, IDatabaseState databaseState, UserManager<AppUser> userManager)
    {
        if (!databaseState.IsReady || (context.User.Identity?.IsAuthenticated ?? false))
        {
            await _next(context);
            return;
        }

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var path = context.Request.Path.Value ?? "/";
        if (ShouldSkip(path))
        {
            await _next(context);
            return;
        }

        try
        {
            var hasUsers = await userManager.Users.AsNoTracking().AnyAsync(context.RequestAborted);
            if (!hasUsers)
            {
                context.Response.Redirect("/Account/Register");
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "First-run user check failed; continuing request pipeline.");
        }

        await _next(context);
    }

    private static bool ShouldSkip(string path)
    {
        foreach (var prefix in SkipPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
