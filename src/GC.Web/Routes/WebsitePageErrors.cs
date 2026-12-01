using Microsoft.AspNetCore.Diagnostics;

namespace GC.Web;

public sealed class WebsitePageErrors : IExceptionHandler
{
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
        else if (http.Request.Path != "/" && http.Request.Path != "/index.html")
            http.Response.Redirect(http.Request.PathBase + "/");
        else
            await Page(http.Response.StatusCode).ExecuteAsync(http);
        return true;
    }
}
