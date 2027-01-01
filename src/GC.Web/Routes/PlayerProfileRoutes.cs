using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

public static class PlayerProfileRoutes
{
    public sealed record Entry(string Kind, string Message, bool AdminOnly);

    // Never take the visitor's identity from a shared URL or a selected player's profile.
    internal static async Task<string> Page(string source,NpgsqlDataSource db,bool staff,bool write,
        Guid? rankedViewer,CancellationToken ct)
    {
        var flags=staff?(write?" data-write=\"true\"":""):" data-public=\"true\"";
        if (rankedViewer is Guid user && (await SteamAccounts.Read(db,user,ct)).ArmaIdentity is Guid self)
            flags+=$" data-self=\"{self:D}\"";
        return source.Replace("<body ","<body"+flags+" ");
    }

    public static void Map(WebApplication app,RouteGroupBuilder community)
    {
        static async Task<IResult> MyProfile(HttpContext http, NpgsqlDataSource db)
        {
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user))
                return Results.Unauthorized();
            var match=await SteamAccounts.Read(db,user,http.RequestAborted);
            return Results.Redirect(match.ArmaIdentity is Guid id ? "/account/player?identity="+id : "/account.html#connections");
        }
        app.MapGet("/players", async (HttpContext http, IAuthorizationService access, NpgsqlDataSource db) =>
        {
            http.Response.Headers.CacheControl="private, no-store";
            var signedIn=http.User.Identity?.IsAuthenticated==true;
            var staff=signedIn && (await access.AuthorizeAsync(http.User,null,ReportReadRequirement.Policy)).Succeeded;
            var write=staff && (await access.AuthorizeAsync(http.User,http,ReportWriteRequirement.Policy)).Succeeded;
            Guid? viewer=signedIn && http.Request.Query["view"]=="leaderboard" &&
                Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)?user:null;
            var page=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Pages","player.html"),http.RequestAborted);
            return Results.Content(await Page(page,db,staff,write,viewer,http.RequestAborted),"text/html");
        }).AllowAnonymous();
        app.MapGet("/account/player", async (HttpContext http,NpgsqlDataSource db) =>
        {
            http.Response.Headers.CacheControl="private, no-store";
            if (string.IsNullOrEmpty(http.Request.Query["identity"])) return await MyProfile(http,db);
            return Results.File(Path.Combine(AppContext.BaseDirectory,"Pages","player.html"),"text/html");
        }).WithMetadata(new Identity.ProtectedPage()).RequireAuthorization();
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
        var reports=app.MapGroup("/api/admin/game").RequireAuthorization(ReportReadRequirement.Policy).RequireRateLimiting("intake");
        reports.AddEndpointFilter(async (context,next)=>{
            context.HttpContext.Response.Headers.CacheControl="private, no-store";
            if(context.HttpContext.RequestServices.GetService<NpgsqlDataSource>() is null)return Results.StatusCode(503);
            return await next(context);
        });
        MapGameplay(community,publicProfile:true);
        MapDirectory(community,admin:false,publicProfile:true);
        community.MapGet("/leaderboard",PlayerLeaderboard.Read);
        MapReads(reports, true);
        MapReads(own, false);
        reports.MapPost("/player/records", Add).RequireAuthorization(ReportWriteRequirement.Policy);
    }

    internal static async Task<Participation.Page> ParticipationPage(NpgsqlDataSource db, AccountRoles roles, string guild,
        string? identity, CancellationToken ct, long? since=null, long? before=null, string search="", string? status=null,
        string? sort=null, bool ascending=false, int offset=0, int limit=50, bool publicDirectory=false)
    {
        // Gateway events and bulk reconciliation maintain badges. Never read Discord per player.
        var lobby=await roles.Lobby(ct,db);
        var page=await Participation.Read(db,guild,lobby.Member,identity,since,before,search,status,sort,ascending,
            offset,limit,ct,roles.FreshSince,lobby.ArmaGm?.Id,lobby.ArmaGm?.Color,publicDirectory);
        // A single palette also covers goals the player has not earned yet.
        return page with { RoleColors = new Dictionary<string,int?> {
            ["Member"]=lobby.MemberColor, ["Voter"]=lobby.VoterColor,
            ["New Guy"]=lobby.NewGuyColor, ["Arma GM"]=lobby.ArmaGm?.Color
        }};
    }

    private static void MapDirectory(RouteGroupBuilder routes,bool admin,bool publicProfile=false)
    {
        async Task<IResult> ReadParticipation(string? identity, string? search, string? status,
            long? since, long? before, string? sort, string? direction, int? offset, int? pageSize,
            NpgsqlDataSource db, AccountRoles roles, IConfiguration config, CancellationToken ct)
        {
            if ((publicProfile && (identity!=null || sort is "votingSeconds" or "eligibleSeconds")) ||
                (!publicProfile && !admin && string.IsNullOrEmpty(identity)) || identity?.Length is 0 or >256 || search?.Length>200 ||
                since is <0 or >253402300799 || before is <0 or >253402300799 || since>=before ||
                status is not (null or "New Guy" or "Member" or "Voter" or "Arma GM" or "Unknown") ||
                direction is not (null or "asc" or "desc") ||
                sort is not (null or "name" or "sessions" or "leaderMissions" or "playSeconds" or "deaths" or "grenades"
                    or "walkMetres" or "driveMetres" or "lastSeen" or "kills" or "shots" or "bandagesOthers"
                    or "longestKillMetres" or "status" or "eligibleSeconds" or "votingSeconds") ||
                offset is <0 or >100000 || pageSize is not (null or 50 or 100 or 200)) return Results.BadRequest();
            var page=await ParticipationPage(db,roles,config["Discord:GuildId"]??"",identity,ct,
                since,before,search??"",status,sort,direction=="asc" || (direction is null && sort=="name"),offset??0,pageSize??50,publicProfile);
            if (!publicProfile)return Results.Ok(page);
            return Results.Ok(new {
                page.Total,page.NextOffset,page.RoleColors,
                players=page.Players.Select(p=>new {p.Identity,p.Name,p.Status,p.StatusColor,p.PlaySeconds,p.Sessions,p.LastSeen,
                    p.Kills,p.Deaths,p.Shots,p.Grenades,p.BandagesOthers,p.WalkMetres,p.DriveMetres,p.LeaderMissions,p.LongestKillMetres})
            });
        }
        if (admin || publicProfile)routes.MapGet("/players", ReadParticipation);
        if (!publicProfile)routes.MapGet("/participation", ReadParticipation);
    }

    private static void MapGameplay(RouteGroupBuilder routes,bool publicProfile=false,bool staff=false)
    {
        static bool Invalid(string identity,long? since,long? before) =>
            string.IsNullOrWhiteSpace(identity) || identity.Length>256 || identity.Contains('\0') || since is <0 or >253402300799 ||
            before is <0 or >253402300799 || since>=before;
        routes.MapGet("/player",async Task<IResult> (string identity,long? since,long? before,Guid? server,Guid? session,
            NpgsqlDataSource db,IConfiguration config,CancellationToken ct)=>{
            if (Invalid(identity,since,before) || server.HasValue!=session.HasValue ||
                (session.HasValue && (since.HasValue || before.HasValue))) return Results.BadRequest();
            var sections=await GameRecords.Sections(db,identity,since,before,server,session,publicProfile,staff,
                config["Discord:GuildId"]??"",ct);
            var player=await GameRecords.Player(db,identity,ct,since,before,server,session,publicProfile:publicProfile,sections:sections);
            return player is null ? Results.NotFound() : Results.Ok(player);
        });
        routes.MapGet("/player/gm-events",async Task<IResult> (string identity,long? since,long? before,Guid? server,Guid? session,
            string? action,string? outcome,string? search,string? cursor,HttpContext http,
            NpgsqlDataSource db,IConfiguration config,CancellationToken ct)=>{
            if(Invalid(identity,since,before))return Results.BadRequest();
            http.Response.Headers.CacheControl="private, no-store";
            var audit=http.User.Identity?.IsAuthenticated==true &&
                (await http.RequestServices.GetRequiredService<IAuthorizationService>()
                    .AuthorizeAsync(http.User,http,SessionReadRequirement.Policy)).Succeeded;
            return await GameRecords.GmEvents(db,identity,since,before,server,session,action,outcome,search,cursor,
                audit,config["Discord:GuildId"]??"",ct) is {} page ? Results.Ok(page):Results.BadRequest();
        });
        routes.MapGet("/player/activity",async Task<IResult> (string identity,string? kind,string? search,string? cursor,string? opponent,
            long? since,long? before,Guid? server,Guid? session,NpgsqlDataSource db,CancellationToken ct)=>
            await GameRecords.Activity(db,identity,ct,kind,search,cursor,since,before,server,session,opponent) is {} page
                ? Results.Ok(page) : Results.BadRequest());
        routes.MapGet("/player/sessions",async Task<IResult> (string identity,int? offset,long? since,long? before,
            string? search,bool? compact,string? sort,string? direction,NpgsqlDataSource db,CancellationToken ct)=>{
            if (Invalid(identity,since,before) || offset is <0 or >100000 || search?.Length>200 ||
                sort is not (null or "date" or "mission" or "kills" or "aiKills" or "deaths" or "longestKillMetres" or "playSeconds") ||
                direction is not (null or "asc" or "desc")) return Results.BadRequest();
            return Results.Ok(await GameRecords.PlayerSessions(db,identity,offset??0,ct,since,before,search??"",
                publicProfile||compact==true,sort,direction=="asc"));
        });
    }

    private static void MapReads(RouteGroupBuilder routes, bool admin)
    {
        MapDirectory(routes,admin);
        MapGameplay(routes,staff:admin);
        routes.MapGet("/player/media", async Task<IResult> (string identity,HttpContext http,NpgsqlDataSource db,CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="no-store";
            var store=http.RequestServices.GetRequiredService<MediaStore>();
            Guid? creator=Guid.TryParse(identity,out var id) && await SteamAccounts.Resolve(db,id,ct) is {} account
                ? await store.Creator(account.DiscordId,null,ct) : null;
            return Results.Ok(new {creatorId=creator});
        });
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
