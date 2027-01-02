using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace GC.Web;

internal static class MediaRoutes
{
    internal sealed record CaptionEdit(string? Caption);
    internal static void Configure(IServiceCollection services)
    {
        services.AddSingleton<MediaStore>();
        services.AddSingleton<MediaDiscord>();
        services.AddSingleton<MediaProviders>();
        services.AddSingleton<MediaCommands>();
        services.AddHostedService<MediaSync>();
        services.AddHttpClient("media-providers", client =>
        {
            client.Timeout=TimeSpan.FromSeconds(12);
            client.MaxResponseContentBufferSize=2*1024*1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GlobalConflicts/1.0 (+https://new.globalconflicts.net)");
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler {AllowAutoRedirect=false});
    }

    internal static async Task<MediaActor?> Actor(HttpContext http,MediaStore store,MediaSpace? space,CancellationToken ct,bool staffReview=false)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user)) return null;
        var services=http.RequestServices;
        if (await Accounts.DiscordIdentity(services.GetRequiredService<NpgsqlDataSource>(),user,ct) is not {} identity)
            return null;
        var roles=await services.GetRequiredService<DiscordDeveloperAccess>().ReadRoles(identity.Subject,ct);
        var publish=space is not null && roles?.Contains(space.Role)==true;
        var catalog=services.GetRequiredService<AccountRoles>();
        var moderator=roles is not null && roles.Overlaps(staffReview
            ? await catalog.ReportReaderIds(ct,fresh:true)
            : await catalog.ReportWriterIds(!HttpMethods.IsGet(http.Request.Method),ct));
        return new(user,identity.Subject,await store.Creator(identity.Subject,null,ct),identity.Name,publish,moderator);
    }

    internal static void Map(WebApplication app)
    {
        app.MapGet("/media",MediaShare.Page);
        if (app.Services.GetService<MediaStore>() is null)
        {
            app.MapGet("/api/media/{**path}",()=>Results.StatusCode(503));
            return;
        }
        var api=app.MapGroup("/api/media");
        api.AddEndpointFilter(async (context,next) =>
        {
            var http=context.HttpContext;
            http.Response.Headers.CacheControl="no-store";
            http.Response.Headers["Referrer-Policy"]="no-referrer";
            if (!HttpMethods.IsGet(http.Request.Method))
            {
                var csrf=http.RequestServices.GetRequiredService<IAntiforgery>();
                try { await csrf.ValidateRequestAsync(http); }
                catch (AntiforgeryValidationException) { return Results.BadRequest(); }
                var store=http.RequestServices.GetRequiredService<MediaStore>();
                var actor=await Actor(http,store,await store.Space(http.RequestAborted),http.RequestAborted);
                if (actor is null) return Results.Unauthorized();
                http.Items[typeof(MediaActor)]=actor;
            }
            return await next(context);
        });
        api.MapGet("",async Task<IResult> (MediaStore store,string? kind,string? search,Guid? creator,Guid? mission,
            Guid? post,int? offset,int? limit,CancellationToken ct) =>
        {
            if (kind is not (null or "photo" or "video" or "live") || search?.Length>120 ||
                search?.Contains('\0')==true || offset is <0 or >100000 || limit is <1 or >48)
                return Results.BadRequest();
            return Results.Ok(await store.Browse(kind,search,creator,mission,post,offset??0,limit??24,ct));
        });
        api.MapGet("/{id:guid}/file",(Guid id,MediaDiscord discord,CancellationToken ct)=>discord.Attachment(id,ct));
        api.MapGet("/creators",async Task<IResult> (MediaStore store,Guid? creator,string? search,bool? manage,
            HttpContext http,CancellationToken ct) =>
        {
            if (search?.Length>120 || search?.Contains('\0')==true) return Results.BadRequest();
            if (manage==true && await Actor(http,store,await store.Space(ct),ct) is not {Moderate:true})
                return Results.Forbid();
            return Results.Ok(await store.Directory(creator,search,manage==true,ct));
        });
        api.MapGet("/me",async (HttpContext http,MediaStore store,MediaProviders providers,IMemoryCache cache,
            Guid? choice,CancellationToken ct) =>
        {
            var space=await store.Space(ct);
            var actor=await Actor(http,store,space,ct);
            var channels=actor?.Creator is Guid id?await store.Channels(id,ct):[];
            var pending=choice.HasValue?cache.Get<MediaConnections.Selection>(choice.Value):null;
            return Results.Ok(new {
                creatorId=actor?.Creator, publish=actor?.Publish??false,moderate=actor?.Moderate??false,
                selection=actor?.Publish==true && pending?.User==actor.User
                    ? new {pending.Provider,channels=pending.Choices}:null,
                uploadUrl=actor?.Publish==true?$"https://discord.com/channels/{space!.Guild}/{space.Uploads}":null,
                twitch=providers.TwitchEnabled,youTubeLive=providers.YouTubeLive,
                channels=channels.Select(ch=>new { ch.Id,ch.Provider,ch.Key,ch.Label,ch.Failure,ch.CheckedAt,ch.AlertsEnabled })
            });
        });
        var writes=api.MapGroup("").RequireAuthorization();
        static MediaActor Caller(HttpContext http)=>(MediaActor)http.Items[typeof(MediaActor)]!;
        writes.MapPost("/connect/{provider}", (HttpContext http,string provider) =>
        {
            var actor=Caller(http);
            if (!actor.Publish) return Results.Forbid();
            if (!http.Request.IsHttps || provider is not ("youtube" or "twitch")) return Results.BadRequest();
            return Results.Challenge(MediaConnections.Start(actor,provider),["discord"]);
        });
        writes.MapPost("/activate/{choice:guid}/{index:int}",async Task<IResult> (Guid choice,int index,bool? profileOnly,
            MediaStore store,MediaProviders providers,IMemoryCache cache,HttpContext http,CancellationToken ct) =>
        {
            var actor=Caller(http);
            if (!actor.Publish) return Results.Forbid();
            if (cache.Get<MediaConnections.Selection>(choice) is not {} pending || actor.User!=pending.User ||
                index<0 || index>=pending.Choices.Length) return Results.NotFound();
            if (pending.Provider=="twitch" && !providers.TwitchEnabled && profileOnly!=true) return Results.StatusCode(503);
            if (await store.Creator(actor.Discord,actor.Name,ct) is not Guid creator) return Results.Forbid();
            var channel=pending.Choices[index];
            if (!await store.Link(creator,pending.Provider,channel.Key,channel.Name,ct,profileOnly!=true)) return Results.Conflict();
            cache.Remove(choice);
            return Results.NoContent();
        });
        writes.MapDelete("/channels/{id:guid}",async (Guid id,HttpContext http,MediaStore store,CancellationToken ct) =>
            await store.Disconnect(id,Caller(http),ct)?Results.NoContent():Results.NotFound());
        writes.MapGet("/missions",async Task<IResult> (string? search,MediaStore store,HttpContext http,CancellationToken ct)=>
        {
            if (search?.Length>100) return Results.BadRequest();
            // Autocomplete is read-only public catalog data. Use the normal
            // short-lived role cache here, keeping every edit freshly authorized.
            var services=http.RequestServices;
            if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user) ||
                await Accounts.DiscordIdentity(services.GetRequiredService<NpgsqlDataSource>(),user,ct) is not {} identity)
                return Results.Forbid();
            var moderators=await services.GetRequiredService<AccountRoles>().MediaModeratorIds(false,ct);
            var allowed=moderators.Append((await store.Space(ct))?.Role);
            if (!await services.GetRequiredService<DiscordDeveloperAccess>().HasAnyRole(identity.Subject,allowed,ct,false))
                return Results.Forbid();
            return Results.Ok(await store.Choices(search,ct));
        });
        writes.MapPut("/{id:guid}/mission/{mission:guid}", (Guid id,Guid mission,HttpContext http,MediaStore store,CancellationToken ct)
            =>Tag(id,mission,Caller(http),store,ct));
        writes.MapDelete("/{id:guid}/mission",(Guid id,HttpContext http,MediaStore store,CancellationToken ct)
            =>Tag(id,null,Caller(http),store,ct));
        writes.MapPut("/{id:guid}/caption",async Task<IResult> (Guid id,CaptionEdit edit,HttpContext http,
            MediaStore store,CancellationToken ct)=>
        {
            var actor=Caller(http);
            if (!actor.Publish && !actor.Moderate) return Results.Forbid();
            if (edit.Caption is null or {Length:>240}) return Results.BadRequest();
            return await store.Caption(id,edit.Caption,actor,ct)?Results.NoContent():Results.NotFound();
        });
        writes.MapDelete("/{id:guid}",async Task<IResult> (Guid id,HttpContext http,MediaStore store,CancellationToken ct)=>
        {
            if (!await store.Remove(id,Caller(http),ct)) return Results.NotFound();
            return Results.NoContent();
        });
        writes.MapDelete("/creators/{id:guid}/role",async Task<IResult> (Guid id,HttpContext http,MediaStore store,
            MediaDiscord discord,CancellationToken ct) =>
        {
            var actor=Caller(http);
            if (!actor.Moderate) return Results.Forbid();
            if (await store.Space(ct) is not {} space || await store.DiscordId(id,ct) is not {} subject)
                return Results.NotFound();
            if (subject==actor.Discord) return Results.BadRequest();
            if (!await discord.Revoke(space,subject,ct)) return Results.Conflict();
            await store.Pause(id,ct);
            await store.Log(actor.User,id,"revoke",ct);
            return Results.NoContent();
        });
    }

    static async Task<IResult> Tag(Guid id,Guid? mission,MediaActor actor,MediaStore store,CancellationToken ct)
    {
        if (!actor.Publish && !actor.Moderate) return Results.Forbid();
        if (await store.Tag(id,null,mission,actor.Discord,actor.Moderate,ct,actor.User)==0) return Results.NotFound();
        return Results.NoContent();
    }
}
