using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
namespace GC.Web;

public static class SiteNavigation
{
    public const string AdminPolicy = "administrator";
    // Opaque cache partition only. It contains no identity, token, roles or access grants.
    private const string MenuCookie = "__Host-GC.Menu";
    private const string InitialAdminHint = "__Host-GC.FirstMenu";
    internal static void PrepareMenu(HttpContext http,AccountRoles.Snapshot membership) =>
        http.Items[typeof(SiteNavigation)] = membership.Roles.Any(r=>r.Access.Contains("Administration"));
    internal static void SetMenuScope(HttpContext http, bool signedIn,AuthenticationProperties? session=null)
    {
        var options = new CookieOptions { Path="/", Secure=true, SameSite=SameSiteMode.Lax, IsEssential=true };
        if (signedIn)
        {
            var scope=Guid.NewGuid().ToString("N");
            // Follow the real cookie expiration. A persistent login must be able
            // to find its own display hints when the browser reopens.
            if(session?.IsPersistent==true)options.Expires=session.ExpiresUtc;
            http.Response.Cookies.Append(MenuCookie,scope,options);
            // The sign-in callback already read membership. Reuse this display-only
            // hint while the first page obtains its authoritative navigation response.
            if(http.Items[typeof(SiteNavigation)] is true)
            {
                options.Expires=null;
                options.MaxAge=TimeSpan.FromSeconds(30);
                http.Response.Cookies.Append(InitialAdminHint,scope,options);
            }
        }
        else
        {
            http.Response.Cookies.Delete(MenuCookie,options);
            http.Response.Cookies.Delete(InitialAdminHint,options);
        }
    }
    public sealed record Page(string Label, string Href, string? Policy = null, bool SignedIn = false, string? AnonymousLabel = null);
    // Add future pages here; protected routes must enforce the same policy.
    public static readonly Page[] Pages = [
        new("Home", "/"), new("Account", "/account.html", AnonymousLabel: "Sign in"),
        new("Events", "/events"), new("Missions", "/missions"), new("Media", "/media"),
        new("After Action Report", "/aar"), new("Donations", "/donations.html"),
        new("Wiki", "https://github.com/Global-Conflicts-ArmA/gc-reforger-missions/wiki"),
        new("Administration", "/admin", ReportReadRequirement.Policy), new("Diagnostics", "/diagnostics", Diagnostics.View)
    ];
    public static void Map(WebApplication app) => app.MapGet("/api/navigation", async Task<IResult> (HttpContext context, IAuthorizationService authorization) =>
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (Identity.SessionUnavailable(context)) return Results.StatusCode(503);
        var signedIn = context.User.Identity?.IsAuthenticated == true;
        if (signedIn != context.Request.Cookies.ContainsKey(MenuCookie))
            SetMenuScope(context,signedIn,context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties);
        var visible = new List<object>();
        foreach (var page in Pages)
        {
            if (page.SignedIn && context.User.Identity?.IsAuthenticated != true) continue;
            if (page.Policy is not null && (!signedIn || !(await authorization.AuthorizeAsync(context.User, context, page.Policy)).Succeeded)) continue;
            var label = context.User.Identity?.IsAuthenticated == true ? page.Label : page.AnonymousLabel ?? page.Label;
            visible.Add(new { Label = label, page.Href });
        }
        return Results.Ok(visible);
    });
}
