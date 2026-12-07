using Microsoft.AspNetCore.Diagnostics;

namespace GC.Web;

public sealed class WebsitePageErrors : IExceptionHandler
{
    internal static bool IsHome(PathString path) => path == "/" || path == "/index.html";

    internal static void UseMaintenancePages(WebApplication app)
    {
        var marker = app.Configuration["Maintenance:DeployMarker"];
        app.Use(async (http,next) =>
        {
            var path = http.Request.Path;
            if ((HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) &&
                (path == "/maintenance" || path == "/maintenance/"))
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!File.Exists(marker))
                {
                    http.Response.Redirect(http.Request.PathBase + "/");
                    return;
                }
                http.Response.Headers.RetryAfter = "60";
                await Results.Content("""
                    <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
                    <title>Under maintenance · Global Conflicts</title><link rel="stylesheet" href="/styles.css"><link rel="stylesheet" href="/site.css"></head>
                    <body class="field"><main class="site-page site-notice"><h1>Under maintenance</h1>
                    <p>This page is temporarily unavailable while we work on the website. Please try again in a few minutes.</p>
                    <p><a href="/">Return to homepage</a></p></main></body></html>
                    ""","text/html; charset=utf-8",statusCode:503).ExecuteAsync(http);
                return;
            }
            if (!IsHome(path) && !path.StartsWithSegments("/api") &&
                (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) &&
                (!Path.HasExtension(path.Value) || string.Equals(Path.GetExtension(path.Value),".html",StringComparison.OrdinalIgnoreCase)
                 || IsDocument(http)) && File.Exists(marker))
            {
                RedirectToMaintenance(http);
                return;
            }
            await next(http);
        });
    }

    private static void RedirectToMaintenance(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Redirect(http.Request.PathBase + "/maintenance");
    }

    internal static bool IsDocument(HttpContext http) =>
        HttpMethods.IsGet(http.Request.Method) && !http.Request.Path.StartsWithSegments("/api") &&
        (http.Request.Headers["Sec-Fetch-Dest"] == "document" ||
         http.Request.GetTypedHeaders().Accept?.Any(a => a.MediaType.Value == "text/html") == true ||
         http.Request.Path.Value?.EndsWith(".html", StringComparison.OrdinalIgnoreCase) == true);

    internal static IResult Page(int status) => status == 404
        ? Identity.Notice("Page not found", "", status)
        : Identity.Notice("Page unavailable", "Please try again in a moment.", status);

    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        Diagnostics.RecordFailure(exception);
        if (!IsDocument(http)) return false;
        http.Response.Headers.CacheControl = "no-store";
        if (http.Request.Path.StartsWithSegments("/playback"))
        {
            await Identity.Notice("Playback unavailable", "The website could not open this recording. Reload this page to retry.", StatusCodes.Status503ServiceUnavailable).ExecuteAsync(http);
        }
        else if (http.Request.Path == "/admin/maps")
            await Identity.Notice("Map packages unavailable", "Reload this page to retry.", StatusCodes.Status503ServiceUnavailable).ExecuteAsync(http);
        else
            await Page(http.Response.StatusCode).ExecuteAsync(http);
        return true;
    }
}
