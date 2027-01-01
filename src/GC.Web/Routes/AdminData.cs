using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

public static class AdminData
{
    public static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/admin").RequireAuthorization(SiteNavigation.AdminPolicy).RequireRateLimiting("intake");
        AdminWorkspace.Map(app);
        var member=app.MapGroup("/api/session-data");
        member.AddEndpointFilter(async (context,next)=>{
            context.HttpContext.Response.Headers.CacheControl="private, no-store";
            if(context.HttpContext.RequestServices.GetService<NpgsqlDataSource>() is null)return Results.StatusCode(503);
            return await next(context);
        });
        GameRecordRoutes.Map(app,routes,member);
        AdminDatabase.Map(routes);
        WorkshopAdmin.Map(app,routes);
        AccountModeration.Map(app.MapGroup("/api/admin").RequireAuthorization(ReportWriteRequirement.Policy).RequireRateLimiting("intake"));
        DatabaseBrowser.Map(routes);
        app.MapGet("/admin/database", () => Results.File(Path.Combine(AppContext.BaseDirectory,"Pages","database.html"),"text/html"))
            .WithMetadata(new Identity.ProtectedPage()).RequireAuthorization(SiteNavigation.AdminPolicy);
        routes.MapGet("/storage/download", BackupDownload.Download);
        routes.MapGet("/storage/guide", () => Results.File(Path.Combine(AppContext.BaseDirectory,"docs","database.md"),"text/plain; charset=utf-8"));
        routes.MapGet("/storage", async (CancellationToken ct) =>
        {
            var config=app.Configuration;
            var connection=config.GetConnectionString("Gc");
            var target=string.IsNullOrWhiteSpace(connection)?null:new NpgsqlConnectionStringBuilder(connection);
            string? directory=null;
            var status=target is null?"Unconfigured":"Unavailable";
            if (target is not null)
            {
                try
                {
                    var db=app.Services.GetRequiredService<NpgsqlDataSource>();
                    await using var query=db.CreateCommand("SELECT setting FROM pg_settings WHERE name='data_directory'");
                    directory=await query.ExecuteScalarAsync(ct) as string;
                    status="Connected";
                }
                catch (NpgsqlException) { }
            }
            var localRoot=Environment.GetEnvironmentVariable("ConnectionStrings__Gc") is null?config["LocalPostgresRoot"]:null;
            return Results.Ok(new { status,host=target?.Host,port=target?.Port,database=target?.Database,
                directory=directory??config["Storage:DataDirectory"]??(localRoot is null?null:Path.Combine(localRoot,"data")),
                backups=BackupDownload.DirectoryPath(config),archive=Location("Ingest:ArchivePath"),keys=Location("Auth:KeysPath"),
                maps=MapPackages.StorageDirectory(config) });
            string? Location(string key) => config[key] is { Length: >0 } path?Path.GetFullPath(path):null;
        });
        DataExplorer.Map(app,routes);
        PlaybackRoutes.Map(app,routes,member);
        MissionRoutes.Map(member.MapGroup("/missions/{server:guid}"),context=>Guid.Parse((string)context.Request.RouteValues["server"]!), publicReport:true);
        MissionRoutes.Map(routes.MapGroup("/missions/{server:guid}"),context=>Guid.Parse((string)context.Request.RouteValues["server"]!));
        routes.MapGet("/data", async (HttpContext context) =>
        {
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            var streams = new List<object>();
            await using (var query = database.CreateCommand("""
                SELECT stream,status,count(*),max(received_at) FROM gc.ingest_receipts GROUP BY stream,status ORDER BY stream,status
                """))
            {
                await using var reader = await query.ExecuteReaderAsync(context.RequestAborted);
                while (await reader.ReadAsync(context.RequestAborted))
                    streams.Add(new { stream = reader.GetString(0), status = reader.GetString(1), batches = reader.GetInt64(2), lastReceived = reader.GetDateTime(3) });
            }
            var recent = new List<object>();
            await using (var query = database.CreateCommand("""
                SELECT server_id,stream,recording_id,revision,byte_count,received_at,status,error_code
                FROM gc.ingest_receipts ORDER BY received_at DESC,server_id,stream,recording_id,revision DESC LIMIT 50
                """))
            {
                await using var reader = await query.ExecuteReaderAsync(context.RequestAborted);
                while (await reader.ReadAsync(context.RequestAborted))
                    recent.Add(new { serverId = reader.GetGuid(0), stream = reader.GetString(1), recordingId = reader.GetGuid(2),
                        revision = reader.GetInt32(3), bytes = reader.GetInt32(4), receivedAt = reader.GetDateTime(5),
                        status = reader.GetString(6), error = reader.IsDBNull(7) ? null : reader.GetString(7) });
            }
            return Results.Ok(new { streams, recent, recentLimit = 50,
                scope = "Website intake database only. Existing Lobby2 importer databases are separate. Processing status applies independently to each stream; missing data is not confirmed zero." });
        });
        MapRecordings(app,routes);
        MapRecordings(app,member,publicReport:true);
    }

    internal static void MapRecordings(WebApplication app,RouteGroupBuilder routes,bool publicReport=false)
    {
        if(publicReport)routes=routes.MapGroup("").AddEndpointFilter(MissionVisibility.Check);
        routes.MapGet("/recordings/{server:guid}/{recording:guid}", async (HttpContext context, Guid server, Guid recording) =>
        {
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            if (database is null) return Results.StatusCode(503);
            var summary = await Recordings.Summary(database, server, recording, context.RequestAborted, includeRevisions:true);
            if (publicReport && summary is not null)
                context.Response.Headers["X-GC-Playback-Batches"] = PlaybackBatchReader.MaximumCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return summary is null ? Results.NotFound() : Results.Ok(summary);
        });
        var batches = routes.MapGet("/recordings/{server:guid}/{recording:guid}/batches/{revision:int:min(0)}", async Task<IResult>
            (HttpContext context, Guid server, Guid recording, int revision) =>
        {
            var span = 1;
            if (context.Request.Query.TryGetValue("count", out var count) &&
                (count.Count != 1 || !int.TryParse(count[0], out span) ||
                 span is < 1 or > PlaybackBatchReader.MaximumCount || revision > int.MaxValue - (span - 1)))
                return Results.BadRequest();
            var db=context.RequestServices.GetService<NpgsqlDataSource>();
            var archive=app.Configuration["Ingest:ArchivePath"];
            if(db is null || !Path.IsPathFullyQualified(archive ?? "")) return Results.StatusCode(503);
            PrivatePath.EnsureOutsideWebRoot(archive!,app.Environment.WebRootPath);
            try
            {
                var pages = await PlaybackBatchReader.Read(db,archive!,server,recording,revision,span,context.RequestAborted);
                if (pages is null) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                return pages.Length == 1 ? Results.Json(pages[0]) : Results.Json(pages.SelectMany(p => p.EnumerateArray()));
            }
            catch(FileNotFoundException) { return Results.NotFound(); }
            catch(InvalidDataException) { return Results.Json(new {error="invalid_batch"},statusCode:503); }
            catch(IOException) { return Results.StatusCode(503); }
        });
        if (publicReport) batches.WithMetadata(new PlaybackRoutes.PublicBatch());
        // Raw range inspection belongs to the data explorer, not the playback viewer.
        if(publicReport)routes=routes.MapGroup("").RequireAuthorization(SessionReadRequirement.Policy);
        routes.MapGet("/recordings/{server:guid}/{recording:guid}/records", async (HttpContext context, Guid server, Guid recording,
            double fromMs, double untilMs, int? afterSequence, int? limit, string? type) =>
        {
            var database = context.RequestServices.GetService<NpgsqlDataSource>();
            var archive = app.Configuration["Ingest:ArchivePath"];
            if (database is null || string.IsNullOrWhiteSpace(archive) || !Path.IsPathFullyQualified(archive))
                return Results.Json(new { error = "archive_not_configured" }, statusCode: 503);
            PrivatePath.EnsureOutsideWebRoot(archive, app.Environment.WebRootPath);
            try
            {
                return Results.Ok(await Recordings.Range(database, archive, server, recording, fromMs, untilMs,
                    afterSequence ?? 0, limit ?? 100, context.RequestAborted, type));
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "invalid_range" }); }
            catch (InvalidDataException) { return Results.Json(new { error = "archive_integrity" }, statusCode: 503); }
            catch (IOException) { return Results.Json(new { error = "archive_unavailable" }, statusCode: 503); }
            catch (UnauthorizedAccessException) { return Results.Json(new { error = "archive_unavailable" }, statusCode: 503); }
        });
    }
}
