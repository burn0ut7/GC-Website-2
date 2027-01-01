using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

// The lists and aggregates are filtered in SQL. Independently protect bookmarked
// URLs, event pages, hit locations and direct recording/batch requests. Only staff
// who can already inspect the session in Administration can drill into a hidden run.
internal static class MissionVisibility
{
    internal static async ValueTask<object?> Check(EndpointFilterInvocationContext context,EndpointFilterDelegate next)
    {
        var http=context.HttpContext;
        var route=http.Request.RouteValues;
        var playback=http.Request.Path.StartsWithSegments("/playback") && http.Request.Query.ContainsKey("recording");
        var recording=playback || route.ContainsKey("recording");
        if(!recording && !route.ContainsKey("session") && !route.ContainsKey("mission"))return await next(context);
        http.Response.Headers.CacheControl="private, no-store";
        if(!Guid.TryParse(playback?http.Request.Query["server"].ToString():route["server"]?.ToString(),out var server) ||
            !Guid.TryParse(playback?http.Request.Query["recording"].ToString():
                (route["recording"]??route["session"]??route["mission"])?.ToString(),out var id))
            return Results.NotFound();
        var db=http.RequestServices.GetService<NpgsqlDataSource>();
        if(db==null)return Results.StatusCode(503);
        await using var q=db.CreateCommand(recording ? """
            SELECT EXISTS(SELECT FROM gc.reported_missions WHERE server_id=$1 AND mission_id=(
                SELECT mission_id FROM gc.telemetry_batches WHERE server_id=$1 AND recording_id=$2 LIMIT 1))
            """ : "SELECT EXISTS(SELECT FROM gc.reported_missions WHERE server_id=$1 AND mission_id=$2)");
        q.Parameters.AddWithValue(server);q.Parameters.AddWithValue(id);
        if(await q.ExecuteScalarAsync(http.RequestAborted) is true)return await next(context);
        if(http.User.Identity?.IsAuthenticated==true &&
           (await http.RequestServices.GetRequiredService<IAuthorizationService>()
               .AuthorizeAsync(http.User,http,ReportReadRequirement.Policy)).Succeeded)return await next(context);
        return Results.NotFound();
    }
}
