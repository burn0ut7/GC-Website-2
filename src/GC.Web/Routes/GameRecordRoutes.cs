using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

public static class GameRecordRoutes
{
    public static void Map(WebApplication app,RouteGroupBuilder admin,RouteGroupBuilder member)
    {
        foreach(var page in new[]{"/sessions","/sessions/{server:guid}/{session:guid}"})
            app.MapGet(page,()=>Results.File(Path.Combine(AppContext.BaseDirectory,"Pages","game-record.html"),"text/html"))
                .WithMetadata(new Identity.ProtectedPage(SessionReadRequirement.Message)).RequireAuthorization(SessionReadRequirement.Policy);

        var management = app.MapGroup("/api/session-management").RequireAuthorization(SessionDeletionRequirement.Policy);
        management.MapGet("/access", (HttpContext h) => { h.Response.Headers.CacheControl="no-store"; return Results.NoContent(); });
        management.MapPut("/{server:guid}/{session:guid}", async (HttpContext h, Guid server, Guid session, SessionEdits.Edit edit, IAntiforgery csrf, NpgsqlDataSource db) =>
        {
            try { await csrf.ValidateRequestAsync(h); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error="Reload the page and try again." }); }
            var user = Guid.Parse(h.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            return await SessionEdits.Save(db,server,session,user,edit,h.RequestAborted) switch
            {
                SessionEdits.Result.Saved => Results.NoContent(),
                SessionEdits.Result.Missing => Results.NotFound(),
                SessionEdits.Result.Conflict => Results.Conflict(new { error="Session data changed. Reload before editing again." }),
                _ => Results.BadRequest(new { error="Check the outcome, winning teams and commander entries." })
            };
        });
        management.MapDelete("/{server:guid}/{session:guid}", async (HttpContext h, Guid server, Guid session, IAntiforgery csrf, NpgsqlDataSource db) =>
        {
            try { await csrf.ValidateRequestAsync(h); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error="Reload the page and try again." }); }
            var user = Guid.Parse(h.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            return await SessionDeletion.Remove(db,server,session,user,h.RequestAborted) ? Results.NoContent() : Results.NotFound();
        });

        MapSessions(app,member.MapGroup("/game"));
        var routes=admin.MapGroup("/game");
        routes.AddEndpointFilter(async (context,next)=>{
            context.HttpContext.Response.Headers.CacheControl="no-store";
            if(context.HttpContext.RequestServices.GetService<NpgsqlDataSource>() is null)return Results.StatusCode(503);
            return await next(context);
        });
        MapSessions(app,routes);
        routes.MapGet("/players",async(string? search,int? offset,int? pageSize,string? sort,string? direction,long? since,HttpContext context,CancellationToken ct)=>
            search?.Length>200 || offset is <0 or >100000 || pageSize is not (null or 50 or 100 or 200) || since is <0 || sort is not (null or "name" or "sessions" or "leaderMissions" or "playSeconds" or "deaths" or "grenades" or "walkMetres" or "driveMetres" or "lastSeen" or "kills" or "shots" or "bandagesOthers")?Results.BadRequest():Results.Ok(await GameRecords.Players(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),search??"",offset??0,ct,sort,direction=="desc" || (direction is null && sort!="name"),since,pageSize??50)));
        PlayerProfileRoutes.Map(app, routes);
    }

    private static void MapSessions(WebApplication app,RouteGroupBuilder routes)
    {
        routes.MapGet("/sessions/{server:guid}/{session:guid}",async (Guid server,Guid session,HttpContext context,CancellationToken ct)=>
            await GameRecords.Session(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),server,session,ct) is {} record?Results.Ok(record):Results.NotFound());
        routes.MapGet("/sessions",async(int? offset,string? search,string? sort,string? direction,bool? mine,long? since,long? before,string? status,bool? replay,HttpContext context,CancellationToken ct)=>
        {
            if (since >= before || status is not (null or "running" or "completed" or "interrupted" or "crashed" or "incomplete" or "idle" or "recorded") || offset is <0 or >100000 || search?.Length>200 || sort is not (null or "time" or "mission" or "map" or "outcome" or "duration" or "players") || direction is not (null or "asc" or "desc")) return Results.BadRequest();
            Guid? user=null;
            if (mine == true)
            {
                if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier),out var id)) return Results.Unauthorized();
                user=id;
            }
            return Results.Ok(await MissionCatalog.Sessions(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),null,null,offset??0,ct,search??"",sort??"time",direction=="asc",user,MapPackages.FromConfiguration(app.Configuration).AvailableMaps(app.Environment.WebRootPath).Select(map => new SessionMapIdentity((string)map!["name"]!, (string)map["worldSuffix"]!)).ToArray(),since,before,status,replay==true));
        });
    }
}
