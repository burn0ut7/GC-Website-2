using System.Security.Claims;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace GC.Web;

internal static class AdminWorkspace
{
    private static readonly SemaphoreSlim summaryGate=new(1,1);
    private static bool Valid(int days)=>days is 1 or 7 or 30 or 90;

    private static async Task<bool> Staff(HttpContext http) =>
        (await http.RequestServices.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(http.User,http,ReportReadRequirement.Policy)).Succeeded;

    internal static void Map(WebApplication app)
    {
        app.MapGet("/admin", async (HttpContext http,IAuthorizationService auth) => {
            http.Response.Headers.CacheControl="private, no-store";
            var mode=(await auth.AuthorizeAsync(http.User,http,SiteNavigation.AdminPolicy)).Succeeded?"admin":
                (await auth.AuthorizeAsync(http.User,http,ReportWriteRequirement.Policy)).Succeeded?"write":
                await Staff(http)?"read":"member";
            var page=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Pages","admin.html"),http.RequestAborted);
            if(mode is "member" or "read")
            {
                page=page.Replace("""<a href="/admin?view=tools" data-view="tools">Tools</a>""","");
                var start=page.IndexOf("<template id=\"systemTools\">",StringComparison.Ordinal);
                page=page.Remove(start,page.IndexOf("</template>",start,StringComparison.Ordinal)+"</template>".Length-start);
            }
            if(mode=="admin" && (await auth.AuthorizeAsync(http.User,http,Diagnostics.View)).Succeeded)
                page=page.Replace("<!-- diagnostics -->","<a href=\"/diagnostics\" data-icon=\"sessions\">Diagnostics</a>");
            return Results.Content(page.Replace("data-access=\"read\"",$"data-access=\"{mode}\""),"text/html");
        }).WithMetadata(new Identity.ProtectedPage()).RequireAuthorization(SessionReadRequirement.Policy);
        if(app.Services.GetService<NpgsqlDataSource>() is null)return;
        var routes=app.MapGroup("/api/admin/workspace")
            .RequireAuthorization(SessionReadRequirement.Policy).RequireRateLimiting("admin-workspace");
        routes.AddEndpointFilter(async (context,next)=>{
            var http=context.HttpContext;
            http.Response.Headers.CacheControl="private, no-store";
            if(http.RequestServices.GetService<NpgsqlDataSource>() is null)return Results.StatusCode(503);
            return await next(context);
        });

        routes.MapGet("/overview",async Task<IResult> (int days,HttpContext http,IMemoryCache cache,NpgsqlDataSource db,CancellationToken ct)=>{
            if(!Valid(days))return Results.BadRequest();
            var staff=await Staff(http);
            var key=("admin-overview",days,staff);
            if(cache.TryGetValue(key,out JsonElement hit))return Results.Ok(hit);
            await summaryGate.WaitAsync(ct);
            try
            {
                if(cache.TryGetValue(key,out hit))return Results.Ok(hit);
                var report=await AdminStatistics.Summary(db,days,ct,staff);
                return Results.Ok(cache.Set(key,report,TimeSpan.FromSeconds(15)));
            }
            finally {summaryGate.Release();}
        });
        routes.MapGet("/players",async Task<IResult> (int days,Guid? server,Guid? session,long? since,HttpContext http,NpgsqlDataSource db,CancellationToken ct)=>{
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if(!Valid(days) || server.HasValue!=session.HasValue ||
                (since.HasValue && (server.HasValue || since<now-days*86400L-7200 || since>now+300)))
                return Results.BadRequest();
            return Results.Ok(await AdminStatistics.Players(db,days,server,session,ct,since,server.HasValue && await Staff(http)));
        });
        routes.MapGet("/players/timeline",async Task<IResult> (long from,long until,NpgsqlDataSource db,CancellationToken ct)=>{
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // The largest bucket spans six local days. Allow daylight-saving transitions.
            if(from<now-91*86400L || from>now+300 || until<=from || until>now+26*3600L || until-from>6*86400L+7200)
                return Results.BadRequest();
            return Results.Ok(await AdminPlayerTimeline.Read(db,from,until,ct));
        });
        routes.MapGet("/issues",async Task<IResult> (int days,int? offset,NpgsqlDataSource db,CancellationToken ct)=>{
            if(!Valid(days)||offset is <0 or >100000)return Results.BadRequest();
            return Results.Ok(await Issues(db,days,offset??0,ct));
        }).RequireAuthorization(ReportWriteRequirement.Policy);
        routes.MapGet("/sessions/{server:guid}/{session:guid}",async Task<IResult> (Guid server,Guid session,NpgsqlDataSource db,CancellationToken ct)=>
            await AdminPerformance.Read(db,server,session,ct) is {} data ? Results.Ok(data) : Results.NotFound()).AddEndpointFilter(MissionVisibility.Check);
        routes.MapGet("/sessions/{server:guid}/{session:guid}/log", async Task<IResult> (
            Guid server,Guid session,int from,int until,string? kind,int? after,bool? download,
            NpgsqlDataSource db,HttpContext http,IAuthorizationService auth,CancellationToken ct)=>{
            if(download==true && !(await auth.AuthorizeAsync(http.User,http,ReportWriteRequirement.Policy)).Succeeded)
                return Results.Forbid();
            return await AdminPerformance.Window(server,session,from,until,kind,after,download,db,ct);
        }).RequireAuthorization(ReportReadRequirement.Policy);
        AdminServerLogs.Map(routes);
        routes.MapGet("/sessions",async Task<IResult>(string? filter,string? q,int? offset,HttpContext http,NpgsqlDataSource db,CancellationToken ct)=>{
            if(offset is <0 or >1000000 || q is {Length:>120} || q?.Contains('\0')==true ||
                filter is not (null or "" or "counted" or "excluded" or "weekend" or "solo" or "no-game" or "unverified"
                    or "quiet" or "vote" or "discord" or "unmatched" or "flagged" or "logs" or "crash"))
                return Results.BadRequest();
            return Results.Ok(await AdminStatistics.Archive(db,filter??"",q?.Trim()??"",offset??0,ct,await Staff(http)));
        });
        routes.MapGet("/server/{server:guid}",async Task<IResult> (Guid server,long? until,NpgsqlDataSource db,CancellationToken ct)=>{
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var end=until??now;
            if(end<now-90*86400L || end>now+60)return Results.BadRequest();
            var frames=await AdminPerformance.Frames(db,server,end-3600,end,ct);
            var resources=await AdminPerformance.Resources(db,server,end-3600,end,ct);
            var sessions=await AdminStatistics.Overlapping(db,server,end-3600,end,ct);
            return Results.Ok(new {start=end-3600,end,server,frames,resources,sessions});
        }).RequireAuthorization(ReportReadRequirement.Policy);
        routes.MapGet("/review/{section}",async Task<IResult> (string section,string? search,string? filter,Guid? id,int? offset,
            HttpContext http,NpgsqlDataSource db,CancellationToken ct)=>{
            if(section is not ("accounts" or "media" or "activity") || offset is <0 or >100000 ||
                search is {Length:>200} || filter is {Length:>32} || search?.Contains('\0')==true || filter?.Contains('\0')==true)
                return Results.BadRequest();
            var staff=await Staff(http);
            var page=await AdminModeration.List(db,app.Configuration["Discord:GuildId"]??"",section,search,filter,id,offset??0,ct,staff);
            return Results.Ok(new {page.Rows,page.Next,self=http.User.FindFirstValue(ClaimTypes.NameIdentifier)});
        });
        routes.MapPost("/media/{id:guid}",AdminModeration.Moderate).RequireAuthorization(ReportWriteRequirement.Policy);
    }

    internal static async Task<AdminModeration.Page> Issues(NpgsqlDataSource db,int days,int offset,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            SELECT jsonb_build_object('server',r.server_id,'id',r.recording_id,'stream',r.stream,
                'revision',r.revision,'received',r.received_at,'status',r.status,'code',r.error_code,'bytes',r.byte_count)::text
            FROM gc.ingest_receipts r WHERE r.received_at>=to_timestamp($1) AND r.status IN ('failed','rejected')
            ORDER BY r.received_at DESC,r.server_id,r.recording_id,r.stream,r.revision
            LIMIT 41 OFFSET $2
            """);
        q.Parameters.AddWithValue(DateTimeOffset.UtcNow.ToUnixTimeSeconds()-days*86400L);
        q.Parameters.AddWithValue(offset);
        var rows=new List<JsonElement>();
        await using var reader=await q.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            if(rows.Count==40)return new(rows,offset+40);
            rows.Add(JsonSerializer.Deserialize<JsonElement>(reader.GetString(0)));
        }
        return new(rows,null);
    }
}
