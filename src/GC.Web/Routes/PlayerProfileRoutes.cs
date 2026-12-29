using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

public static class PlayerProfileRoutes
{
    public sealed record Entry(string Kind, string Message, bool AdminOnly);

    public static void Map(WebApplication app, RouteGroupBuilder admin)
    {
        static IResult Page() => Results.File(Path.Combine(AppContext.BaseDirectory,
            "Pages","game-record.html"),"text/html");
        app.MapGet("/players", async (HttpContext http, IAuthorizationService access, NpgsqlDataSource db) =>
        {
            http.Response.Headers.CacheControl="no-store";
            if ((await access.AuthorizeAsync(http.User,null,SiteNavigation.AdminPolicy)).Succeeded)
                return Page();
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user))
                return Results.Unauthorized();
            var match=await SteamAccounts.Read(db,user,http.RequestAborted);
            return Results.Redirect(match.ArmaIdentity is Guid id ? "/account/player?identity="+id : "/account.html#connections");
        }).WithMetadata(new Identity.ProtectedPage()).RequireAuthorization();
        app.MapGet("/account/player", Page)
            .WithMetadata(new Identity.ProtectedPage()).RequireAuthorization();
        var own = app.MapGroup("/api/account/game").RequireAuthorization();
        own.AddEndpointFilter(async (context,next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var db = http.RequestServices.GetService<NpgsqlDataSource>();
            if (db is null) return Results.StatusCode(503);
            if (!Guid.TryParse(http.Request.Query["identity"],out var identity) ||
                !Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user) ||
                (await SteamAccounts.Resolve(db,identity,http.RequestAborted))?.UserId != user)
                return Results.Forbid();
            return await next(context);
        });
        MapReads(admin, true);
        MapReads(own, false);
        admin.MapPost("/player/records", Add);
    }

    private static void MapReads(RouteGroupBuilder routes, bool admin)
    {
        async Task<IResult> ReadParticipation(string? identity, string? search, string? status,
            long? since, long? before, string? sort, string? direction, int? offset, int? pageSize,
            NpgsqlDataSource db, AccountRoles roles, IConfiguration config, CancellationToken ct)
        {
            if ((!admin && string.IsNullOrEmpty(identity)) || identity?.Length is 0 or >256 || search?.Length>200 ||
                since is <0 or >253402300799 || before is <0 or >253402300799 || since>=before ||
                status is not (null or "New Guy" or "Member" or "Voter" or "Arma GM" or "Unknown") ||
                sort is not (null or "name" or "sessions" or "leaderMissions" or "playSeconds" or "deaths" or "grenades"
                    or "walkMetres" or "driveMetres" or "lastSeen" or "kills" or "shots" or "bandagesOthers"
                    or "status" or "eligibleSeconds" or "votingSeconds") ||
                offset is <0 or >100000 || pageSize is not (null or 50 or 100 or 200)) return Results.BadRequest();
            var lobby = await roles.Lobby(ct);
            var guild = config["Discord:GuildId"]??"";
            var cutoff = roles.FreshSince;
            Task<Participation.Page> Read() => Participation.Read(db,guild,lobby.Member,identity,
                since,before,search??"",status,sort,direction=="asc" || (direction is null && sort=="name"),offset??0,pageSize??50,ct,cutoff,
                lobby.ArmaGm?.Id,lobby.ArmaGm?.Color);
            if (identity != null)
            {
                if (Guid.TryParse(identity,out var id) && await SteamAccounts.Resolve(db,id,ct) is {} account)
                    await roles.Read(db,account.DiscordId,ct);
                return Results.Ok(await Read());
            }
            var page = await Read();
            if (lobby.Member is null) return Results.Ok(page);
            var visible = page.Players.Where(p => p.Linked && p.Status=="Unknown").Select(p => p.Identity.ToLowerInvariant()).ToArray();
            if (visible.Length == 0 && status is null) return Results.Ok(page);
            var stale = await Participation.StaleSubjects(db,guild,visible,status is null ? null : search??"",cutoff,ct);
            if (stale.Count == 0) return Results.Ok(page);
            var refreshed = 0;
            await Parallel.ForEachAsync(stale.Take(8),new ParallelOptions { MaxDegreeOfParallelism=2,CancellationToken=ct },
                async (subject,token) => {
                    if ((await roles.Read(db,subject,token)).Status!="unavailable") Interlocked.Increment(ref refreshed);
                });
            if (refreshed == 0) return Results.Ok(page);
            return Results.Ok((await Read()) with { RefreshPending = stale.Count > 8 });
        }
        if (admin) routes.MapGet("/players", ReadParticipation);
        routes.MapGet("/player/media", async Task<IResult> (string identity,HttpContext http,NpgsqlDataSource db,CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="no-store";
            var store=http.RequestServices.GetRequiredService<MediaStore>();
            Guid? creator=Guid.TryParse(identity,out var id) && await SteamAccounts.Resolve(db,id,ct) is {} account
                ? await store.Creator(account.DiscordId,null,ct) : null;
            return Results.Ok(new {creatorId=creator});
        });
        routes.MapGet("/participation", ReadParticipation);
        routes.MapGet("/player",async(string identity,HttpContext context,CancellationToken ct)=>
            identity.Length is 0 or >256?Results.BadRequest():await GameRecords.Player(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),identity,ct) is {} player?Results.Ok(player):Results.NotFound());
        routes.MapGet("/player/roles", async (string identity, NpgsqlDataSource db, AccountRoles roles, CancellationToken ct) =>
        {
            if (!Guid.TryParse(identity, out var id)) return new AccountRoles.Snapshot("unlinked", []);
            if (await SteamAccounts.Resolve(db, id, ct) is not {} account)
                return new AccountRoles.Snapshot("unlinked", [], Detail: await SteamAccounts.MissingLinkReason(db,id,ct) switch {
                    "awaiting_server" => "The game server hasn’t reported a Steam ID for this player yet.",
                    "conflict" => "Conflicting game and Steam identities prevent a verified Discord match.",
                    "steam_not_linked" => "This player’s Steam ID isn’t linked to a website account.",
                    _ => "No linked Discord account."
                });
            return await roles.Read(db, account.DiscordId, ct);
        });
        routes.MapGet("/player/sessions",async(string identity,int? offset,HttpContext context,CancellationToken ct)=>
            identity.Length is 0 or >256 || offset is <0 or >100000?Results.BadRequest():Results.Ok(await GameRecords.PlayerSessions(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),identity,offset??0,ct)));
        routes.MapGet("/player/records", async Task<IResult> (string identity, long? before,
            NpgsqlDataSource db, CancellationToken ct) =>
        {
            if (identity.Length is 0 or >256 || before is <=0) return Results.BadRequest();
            await using var query=db.CreateCommand("""
                SELECT id,kind,message,admin_only,author_name,created_at FROM gc.player_records
                WHERE identity=$1 AND ($2 OR NOT admin_only) AND id<$3 ORDER BY id DESC LIMIT 51
                """);
            query.Parameters.AddWithValue(identity);
            query.Parameters.AddWithValue(admin);
            query.Parameters.AddWithValue(before ?? long.MaxValue);
            await using var reader=await query.ExecuteReaderAsync(ct);
            var items=new List<object>();
            long? cursor=null;
            while(await reader.ReadAsync(ct))
            {
                if(items.Count==50)return Results.Ok(new {items,next=cursor});
                cursor=reader.GetInt64(0);
                items.Add(new {kind=reader.GetString(1),message=reader.GetString(2),
                    adminOnly=reader.GetBoolean(3),author=reader.GetString(4),createdAt=reader.GetDateTime(5)});
            }
            return Results.Ok(new {items,next=(long?)null});
        });
    }

    private static async Task<IResult> Add(string identity, Entry entry, HttpContext http,
        NpgsqlDataSource db, IAntiforgery csrf, CancellationToken ct)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var author))
            return Results.Unauthorized();
        var message=entry.Message?.Trim();
        if (identity.Length is 0 or >256 || string.IsNullOrEmpty(message) || message.Length>2000 ||
            message.Contains('\0') || entry.Kind is not ("warning" or "ban" or "note") ||
            (entry.AdminOnly && entry.Kind!="note")) return Results.BadRequest();
        await using var query=db.CreateCommand("""
            INSERT INTO gc.player_records(identity,author,author_name,kind,message,admin_only)
            SELECT $1,user_id,display_name,$3,$4,$5 FROM gc.account_preferences
            WHERE user_id=$2 AND EXISTS(SELECT 1 FROM gc.mission_players WHERE identity=$1)
            """);
        query.Parameters.AddWithValue(identity);
        query.Parameters.AddWithValue(author);
        query.Parameters.AddWithValue(entry.Kind);
        query.Parameters.AddWithValue(message);
        query.Parameters.AddWithValue(entry.AdminOnly);
        return await query.ExecuteNonQueryAsync(ct)==1 ? Results.NoContent() : Results.NotFound();
    }
}
