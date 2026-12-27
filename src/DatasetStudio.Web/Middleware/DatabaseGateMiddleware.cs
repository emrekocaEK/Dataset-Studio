using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Web.Middleware;

public sealed class DatabaseGateMiddleware
{
    private static readonly string[] AllowedPrefixes =
    [
        "/setup",
        "/health",
        "/culture",
        "/lib",
        "/css",
        "/js",
        "/images",
        "/favicon",
        "/_framework"
    ];

    private readonly RequestDelegate _next;

    public DatabaseGateMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IDatabaseState databaseState)
    {
        if (databaseState.IsReady)
        {
            await _next(context);
            return;
        }

        var path = context.Request.Path.Value ?? "/";
        if (IsAllowedPath(path))
        {
            await _next(context);
            return;
        }

        if (IsJsonOrAjaxRequest(context.Request, path))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                status = "db_unavailable",
                error = databaseState.LastError ?? "Database connection is not configured or unavailable.",
                setupUrl = "/Setup/Database"
            });
            return;
        }

        context.Response.Redirect("/Setup/Database");
    }

    private static bool IsAllowedPath(string path)
    {
        foreach (var prefix in AllowedPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsJsonOrAjaxRequest(HttpRequest request, string path)
    {
        if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/hubs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = request.Headers.Accept.ToString();
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase) &&
               !accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }
}
