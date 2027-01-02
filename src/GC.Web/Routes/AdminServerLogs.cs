using System.Security.Claims;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal static class AdminServerLogs
{
    private static readonly SemaphoreSlim readers=new(2,2);
    internal static void Map(RouteGroupBuilder workspace)
    {
        var session=workspace.MapGroup("/sessions/{server:guid}/{session:guid}");
        session.MapGet("/disconnects",async Task<IResult>(Guid server,Guid session,int? offset,bool? flagged,NpgsqlDataSource db,CancellationToken ct)=>{
            if(offset is <0 or >1000000)return Results.BadRequest();
            return Results.Ok(await ServerLogs.Disconnects(db,server,session,offset??0,flagged??false,ct));
        }).RequireAuthorization(ReportReadRequirement.Policy);
        // Full engine files can include sensitive launch parameters. A report
        // reader or moderator alone must never receive raw data or previews.
        session.MapGet("/console",Preview).RequireAuthorization(SiteNavigation.AdminPolicy);
        session.MapGet("/logs.zip",Download).RequireAuthorization(SiteNavigation.AdminPolicy);
    }

    private static string? Root(IConfiguration config,IWebHostEnvironment environment)
    {
        var path=config["Ingest:ArchivePath"];
        if(string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))return null;
        PrivatePath.EnsureOutsideWebRoot(path,environment.WebRootPath);
        return path;
    }

    private static async Task<IResult> Preview(Guid server,Guid session,string? filter,string? q,int? after,bool? launch,
        NpgsqlDataSource db,IConfiguration config,IWebHostEnvironment environment,CancellationToken ct)
    {
        if(filter is not (null or "focused" or "issues" or "all") || after<0 || q is {Length:>120} || q?.Contains('\0')==true)
            return Results.BadRequest();
        if(Root(config,environment) is not {} root || await ServerLogs.Find(db,server,session,ct) is not {} file)
            return Results.NotFound();
        if(!await readers.WaitAsync(0,ct))return Results.StatusCode(429);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return Results.Ok(await ServerLogs.Read(root,server,file,filter??"focused",q?.Trim(),after??0,launch??false,limit.Token));
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return Results.StatusCode(503);}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){return Results.NotFound();}
        finally {readers.Release();}
    }

    private static async Task<IResult> Download(Guid server,Guid session,HttpContext http,NpgsqlDataSource db,IConfiguration config,
        IWebHostEnvironment environment,ILoggerFactory logger,CancellationToken ct)
    {
        if(Root(config,environment) is not {} root || await ServerLogs.Find(db,server,session,ct) is not {} file)
            return Results.NotFound();
        try
        {
            var stream=ServerLogs.Open(root,server,file);
            http.Response.Headers.XContentTypeOptions="nosniff";
            logger.CreateLogger("AdminServerLogs").LogInformation("Admin {User} requested engine logs for {Server}/{Session}",
                http.User.FindFirstValue(ClaimTypes.NameIdentifier),server,session);
            return Results.File(stream,"application/zip",$"Reforger-{file.Opened:yyyyMMdd-HHmmss}Z-{session:N}.zip",enableRangeProcessing:true);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){return Results.NotFound();}
    }
}
