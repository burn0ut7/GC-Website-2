using System.Text.Json;
using Npgsql;

namespace GC.Web;

internal sealed partial class MediaStore
{
    internal async Task<MediaVideo[]> Older(Guid channel,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            SELECT remote_id,published_at FROM gc.media_posts
            WHERE channel_id=$1 AND kind='video' AND removed_at IS NULL
                AND verified_at<now()-interval '6 hours'
            ORDER BY verified_at LIMIT 20
            """);
        q.Parameters.AddWithValue(channel);
        List<MediaVideo> rows=[];
        await using var r=await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(new(r.GetString(0),"",r.GetDateTime(1),false));
        return rows.ToArray();
    }

    // Keep outages from advertising an old stream indefinitely. Stop showing
    // provider metadata we cannot refresh, retaining the mission link for recovery.
    internal async Task Expire(CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH stale AS (
                UPDATE gc.media_posts p SET ended_at=now(),announce_at=NULL,title=''
                FROM gc.media_creators c
                WHERE c.id=p.creator_id AND c.guild_id=$1 AND p.channel_id IS NOT NULL
                    AND p.removed_at IS NULL AND p.ended_at IS NULL
                    AND ((p.kind='live' AND p.verified_at<=now()-interval '10 minutes')
                        OR p.verified_at<now()-interval '28 days')
                RETURNING p.alert_id
            )
            INSERT INTO gc.media_deletions(channel_id,message_id)
            SELECT s.alerts_id,p.alert_id FROM stale p JOIN gc.media_spaces s ON s.guild_id=$1
            WHERE p.alert_id IS NOT NULL ON CONFLICT DO NOTHING
            """);
        q.Parameters.AddWithValue(Guild);
        await q.ExecuteNonQueryAsync(ct);
    }

    internal async Task Save(MediaChannel channel,MediaSnapshot snapshot,CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await using var guard=new NpgsqlCommand("""
            UPDATE gc.media_channels SET label=coalesce(nullif($2,''),label)
            WHERE id=$1 AND disconnected_at IS NULL AND alerts_enabled
            """,connection,tx);
        guard.Parameters.AddWithValue(channel.Id);
        guard.Parameters.AddWithValue(snapshot.Login??"");
        if (await guard.ExecuteNonQueryAsync(ct)==0) return;
        if (snapshot.Unavailable is {Length:>0} unavailable)
        {
            await using var withdraw=new NpgsqlCommand("""
                WITH hidden AS (
                    UPDATE gc.media_posts SET removed_at=now(),title='',announce_at=NULL
                    WHERE channel_id=$1 AND remote_id=ANY($2) AND removed_at IS NULL RETURNING alert_id
                )
                INSERT INTO gc.media_deletions(channel_id,message_id)
                SELECT s.alerts_id,h.alert_id FROM hidden h JOIN gc.media_spaces s ON s.guild_id=$3
                WHERE h.alert_id IS NOT NULL ON CONFLICT DO NOTHING
                """,connection,tx);
            withdraw.Parameters.AddWithValue(channel.Id);
            withdraw.Parameters.AddWithValue(unavailable);
            withdraw.Parameters.AddWithValue(Guild);
            await withdraw.ExecuteNonQueryAsync(ct);
        }
        if (snapshot.LiveChecked)
        {
            // Retire "Live" alerts before a YouTube broadcast turns into its
            // archived video. Keep a single gallery entry and its mission tag.
            await using var expired=new NpgsqlCommand("""
                WITH finished AS (
                    UPDATE gc.media_posts SET ended_at=now(),title='',announce_at=NULL
                    WHERE channel_id=$1 AND kind='live' AND ended_at IS NULL AND removed_at IS NULL
                        AND NOT (remote_id=ANY($2)) RETURNING alert_id
                )
                INSERT INTO gc.media_deletions(channel_id,message_id)
                SELECT s.alerts_id,f.alert_id FROM finished f JOIN gc.media_spaces s ON s.guild_id=$3
                WHERE f.alert_id IS NOT NULL ON CONFLICT DO NOTHING
                """,connection,tx);
            expired.Parameters.AddWithValue(channel.Id);
            expired.Parameters.AddWithValue(snapshot.Videos.Where(x=>x.Live).Select(x=>x.Id).ToArray());
            expired.Parameters.AddWithValue(Guild);
            await expired.ExecuteNonQueryAsync(ct);
        }
        foreach (var video in snapshot.Videos)
        {
            // A stream already in progress is current. Past uploads are never announced.
            await using var add=new NpgsqlCommand("""
                INSERT INTO gc.media_posts(creator_id,channel_id,provider,remote_id,kind,title,published_at,announce_at)
                SELECT $1,$2,$3,$4,$5,$6,$7,now()
                WHERE $5='live' OR $7::timestamptz>=$8 OR EXISTS (
                    SELECT FROM gc.media_posts WHERE channel_id=$2 AND remote_id=$4)
                ON CONFLICT(provider,remote_id) DO UPDATE SET
                    title=excluded.title,kind=excluded.kind,verified_at=now(),ended_at=NULL,
                    alert_id=CASE WHEN media_posts.kind<>excluded.kind THEN NULL ELSE media_posts.alert_id END
                WHERE media_posts.removed_at IS NULL AND media_posts.channel_id=excluded.channel_id
                """,connection,tx);
            add.Parameters.AddWithValue(channel.CreatorId);
            add.Parameters.AddWithValue(channel.Id);
            add.Parameters.AddWithValue(channel.Provider);
            add.Parameters.AddWithValue(video.Id);
            add.Parameters.AddWithValue(video.Live?"live":"video");
            add.Parameters.AddWithValue(video.Title);
            add.Parameters.AddWithValue(video.Published);
            add.Parameters.AddWithValue(channel.LinkedAt);
            await add.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    internal sealed record Alert(Guid Id, string Discord, string Creator, string Title, string Kind,
        string Provider, string Key,string Channel);
    internal async Task<Alert?> Pending(CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH due AS (
                SELECT id,discord_id,creator,channel FROM gc.media_gallery
                WHERE guild_id=$1 AND announce_at<=now() AND alert_id IS NULL
                ORDER BY announce_at LIMIT 1
            )
            UPDATE gc.media_posts p SET announce_at=now()+interval '1 minute' FROM due d
            WHERE p.id=d.id AND p.announce_at<=now() AND p.removed_at IS NULL AND p.hidden_at IS NULL
            RETURNING p.id,d.discord_id,d.creator,p.title,p.kind,p.provider,p.remote_id,d.channel
            """);
        q.Parameters.AddWithValue(Guild);
        await using var r=await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?new(r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetString(3),
            r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7)):null;
    }

    internal async Task Delivered(Guid id,string? message,CancellationToken ct)
    {
        // Removal might have raced the HTTP send. Queue the new message for deletion too.
        await using var q=db.CreateCommand("""
            WITH sent AS (
                UPDATE gc.media_posts SET alert_id=nullif($2,''),announce_at=NULL WHERE id=$1
                RETURNING removed_at,ended_at,hidden_at,alert_id
            )
            INSERT INTO gc.media_deletions(channel_id,message_id)
            SELECT s.alerts_id,p.alert_id FROM sent p JOIN gc.media_spaces s ON s.guild_id=$3
            WHERE p.alert_id IS NOT NULL AND (p.removed_at IS NOT NULL OR p.ended_at IS NOT NULL OR p.hidden_at IS NOT NULL)
            ON CONFLICT DO NOTHING
            """);
        q.Parameters.AddWithValue(id);
        q.Parameters.AddWithValue(message??"");
        q.Parameters.AddWithValue(Guild);
        await q.ExecuteNonQueryAsync(ct);
    }
}

internal sealed class MediaSync(MediaStore store,MediaDiscord discord,DiscordDeveloperAccess access,
    MediaProviders providers, GameChat chat, ILogger<MediaSync> logger) : BackgroundService
{
    internal async Task Poll(MediaSpace space,MediaChannel channel,CancellationToken ct)
    {
        var owner=await store.DiscordId(channel.CreatorId,ct);
        var roles=owner is null?null:await access.ReadRoles(owner,ct);
        if (roles is null || !roles.Contains(space.Role) || !channel.AlertsEnabled ||
            channel.Provider=="twitch" && !providers.TwitchEnabled)
        {
            var error=roles is null?"unavailable":!roles.Contains(space.Role)?"role":"setup";
            if (error=="role") { await store.Pause(channel.CreatorId,ct); return; }
            await store.Checked(channel,error,ct);
            return;
        }
        try
        {
            var snapshot=await providers.Read(channel,ct,await store.Older(channel.Id,ct));
            await store.Save(channel,snapshot,ct);
            await store.Checked(channel,null,ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("{Provider} media check failed ({Cause})",channel.Provider,ex.GetType().Name);
            await store.Checked(channel,"unavailable",ct);
        }
    }

    internal async Task Alerts(MediaSpace space,CancellationToken ct)
    {
        using var client=discord.Bot();
        for (var i=0;i<5 && await store.Pending(ct) is {} next;i++)
        {
            var roles=await access.ReadRoles(next.Discord,ct);
            if (roles is null) return;
            if (!roles.Contains(space.Role)) { await store.Delivered(next.Id,null,ct); continue; }
            var youtube=next.Provider=="youtube";
            var live=next.Kind=="live";
            var jump=youtube ? "https://www.youtube.com/watch?v="+next.Key :
                live ? "https://www.twitch.tv/"+next.Channel : "https://www.twitch.tv/videos/"+next.Key;
            var embed=new
            {
                title=Discord.Format.Sanitize(next.Title.Length==0?"Arma Reforger":next.Title),
                url=jump,
                author=new { name=next.Creator, url="https://new.globalconflicts.net/media?post="+next.Id },
                color=live?0xD74747:0xD4B874,
                footer=new { text=(live?"Live on ":"New video on ")+(youtube?"YouTube":"Twitch") }
            };
            using var response=await client.PostAsJsonAsync($"channels/{space.Alerts}/messages",new {
                embeds=new[]{embed},allowed_mentions=new { parse=Array.Empty<string>() },
                nonce=next.Id.ToString("N")[..24],enforce_nonce=true
            },ct);
            response.EnsureSuccessStatusCode();
            var sent=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (MediaDiscord.Text(sent,"channel_id")!=space.Alerts || !ulong.TryParse(MediaDiscord.Text(sent,"id"),out var id))
                throw new InvalidDataException("Unexpected alert response");
            await store.Delivered(next.Id,id.ToString(),ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (store.Guild.Length==0) return;
        var reconcile=DateTime.MinValue;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(15));
        async Task Try(string operation,Func<Task> action)
        {
            try { await action(); }
            catch(Exception ex) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Media {Operation} deferred ({Cause})",operation,ex.GetType().Name); }
        }
        do
        {
            await Try("setup",()=>discord.Load(ct));
            if (discord.Current is not {} space) continue;
            await Try("cleanup",()=>discord.Clean(space,ct));
            if (DateTime.UtcNow>=reconcile)
            {
                reconcile=DateTime.UtcNow.AddMinutes(2);
                await Try("provider expiry",()=>store.Expire(ct));
                if (chat.ContentEnabled) await Try("Discord sync",()=>discord.CatchUp(space,ct));
            }
            await Try("channels",async () =>
            {
                for (var i=0;i<8 && await store.Claim(ct) is {} channel;i++) await Poll(space,channel,ct);
            });
            await Try("notifications",()=>Alerts(space,ct));
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
