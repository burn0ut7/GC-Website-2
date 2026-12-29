using Discord;
using Discord.WebSocket;
using Npgsql;

namespace GC.Web;

// Only the signed setup operation may send. The periodic job only edits.
internal sealed class ServerViewer(DiscordRoleGateway gateway,GameChat chat,IServiceProvider services,
    ILogger<ServerViewer> logger) : BackgroundService
{
    private const ulong Channel=1337519305650339951;
    private SocketGuild? Guild => gateway.PollGuild is { Id:GameChat.Guild } guild ? guild : null;
    private string? PublishedActivity => gateway.PublishedPresence?.Text;
    private Guid? ActiveSession => chat.ActiveSession(DateTime.UtcNow);

    private static async Task<ulong?> MessageId(NpgsqlDataSource db,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("SELECT message_id FROM gc.server_viewer WHERE channel_id=$1");
        cmd.Parameters.AddWithValue((long)Channel);
        return await cmd.ExecuteScalarAsync(ct) is long id ? (ulong)id : null;
    }

    private async Task<ServerStatus> Read(NpgsqlDataSource db,CancellationToken ct)
    {
        var sample=await GamePresence.Snapshot(db,ct,ActiveSession);
        if (sample is { Names:null, Presence:{ Session:Guid session, Players:>0 } })
        {
            var names=await DiscordPlayers.Names(db,session,ct);
            if (names.Count==sample.Presence.Players) sample=sample with { Names=names.ToArray() };
        }
        return sample;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var db=services.GetService<NpgsqlDataSource>();
        if (db==null) return;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                if (Guild is not {} guild || guild.GetTextChannel(Channel) is not {} room ||
                    await MessageId(db,ct) is not ulong id) continue;
                var card=ViewerEmbed.Build(await Read(db,ct),guild.IconUrl);
                await room.ModifyMessageAsync(id,p=>{ p.Embed=card; p.AllowedMentions=AllowedMentions.None; },
                    new RequestOptions { CancelToken=ct });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Server viewer edit failed ({Cause})",ex.GetType().Name); }
        }
    }

    internal static async Task<IResult> Operation(HttpContext http,ServerViewer viewer,NpgsqlDataSource db,IConfiguration config,CancellationToken ct)
    {
        var sample=await viewer.Read(db,ct);
        // During startup the bot reports launch progress while the card tracks the host.
        var expected=(await GamePresence.ForDiscord(db,WebMissionLaunch.Server(config),ct,
            viewer.ActiveSession)).Text;
        var activity=viewer.PublishedActivity;
        await using var diagnostic=db.CreateCommand("""
            SELECT json_build_object('source',live->'source','config',live->'config','a2s',live->'a2s')::text
            FROM gc.game_host_status
            """);
        var host=await diagnostic.ExecuteScalarAsync(ct) as string;
        if (viewer.Guild is not {} guild || guild.GetTextChannel(Channel) is not {} room)
            return Results.Ok(new {verified=false,error="Channel unavailable",activity});
        var permissions=guild.CurrentUser.GetPermissions(room);
        if (!permissions.ViewChannel || !permissions.ReadMessageHistory)
            return Results.Ok(new {verified=false,error="Cannot read viewer history",activity});
        var options=new RequestOptions { CancelToken=ct, RetryMode=RetryMode.AlwaysFail };
        var recent=(await room.GetMessagesAsync(100,options:options).FlattenAsync()).ToArray();
        var existing=recent.Where(m=>m.Author.Id==guild.CurrentUser.Id &&
            m.Embeds.Any(e=>e.Title==ViewerEmbed.Title)).ToArray();
        var id=await MessageId(db,ct);
        if (HttpMethods.IsPost(http.Request.Method) && id==null && existing.Length<=1 &&
            permissions.SendMessages && permissions.EmbedLinks)
        {
            await using var claim=db.CreateCommand("""
                INSERT INTO gc.server_viewer(channel_id) VALUES($1) ON CONFLICT DO NOTHING
                """);
            claim.Parameters.AddWithValue((long)Channel);
            var first=await claim.ExecuteNonQueryAsync(ct)==1;
            if (first || existing.Length==1)
            {
                var message=existing.SingleOrDefault() ?? await room.SendMessageAsync(
                    embed:ViewerEmbed.Build(sample,guild.IconUrl),allowedMentions:AllowedMentions.None,options:options);
                await using var save=db.CreateCommand("""
                    UPDATE gc.server_viewer SET message_id=$2 WHERE channel_id=$1 AND message_id IS NULL
                    """);
                save.Parameters.AddWithValue((long)Channel);
                save.Parameters.AddWithValue((long)message.Id);
                await save.ExecuteNonQueryAsync(ct);
                id=await MessageId(db,ct);
            }
        }
        var post=id.HasValue ? await ((IMessageChannel)room).GetMessageAsync(id.Value,CacheMode.AllowDownload,options) : null;
        var embed=post?.Embeds.FirstOrDefault();
        var verified=(!sample.Presence.Playing || !string.IsNullOrWhiteSpace(sample.Mission)) &&
            post?.Author.Id==guild.CurrentUser.Id && embed?.Title==ViewerEmbed.Title &&
            embed.Timestamp>DateTimeOffset.UtcNow.AddMinutes(-2) && existing.Length<=1 &&
            embed.Fields.Take(4).Select(f=>f.Value).SequenceEqual(
                ViewerEmbed.Build(sample,guild.IconUrl).Fields.Take(4).Select(f=>f.Value)) &&
            embed.Fields.Any(f=>f.Name=="Player list") && activity==expected;
        return Results.Ok(new {verified,activity,host,expected,room.Name,permissions.SendMessages,
            permissions.EmbedLinks,messageId=id?.ToString(),edited=post?.EditedTimestamp,updated=embed?.Timestamp,
            status=embed?.Fields.Take(4).Select(f=>f.Value),sample.Presence.Players,roster=sample.Names?.Length,owned=existing.Length,
            recent=recent.Take(4).Select(m=>new {m.Author.IsBot,ours=m.Author.Id==guild.CurrentUser.Id,
                m.Timestamp,fields=m.Embeds.SelectMany(e=>e.Fields.Select(f=>f.Name))})});
    }
}
