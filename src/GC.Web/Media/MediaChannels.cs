using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using GC.Infrastructure;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace GC.Web;

internal sealed partial class MediaStore
{
    internal async Task<bool> Link(Guid creator,string provider,string key,string label,CancellationToken ct,bool alerts=true)
    {
        await using var q=db.CreateCommand("""
            INSERT INTO gc.media_channels(creator_id,provider,channel_key,label,alerts_enabled)
            SELECT $1,$2,$3,$4,$6 WHERE EXISTS (
                SELECT FROM gc.media_creators c WHERE c.guild_id=$5 AND c.id=$1)
            ON CONFLICT(creator_id,provider) WHERE disconnected_at IS NULL DO UPDATE SET
                alerts_enabled=true, linked_at=now(), next_check=now(), failure=NULL
            WHERE NOT media_channels.alerts_enabled AND excluded.alerts_enabled
                AND media_channels.channel_key=excluded.channel_key
            """);
        q.Parameters.AddWithValue(creator);
        q.Parameters.AddWithValue(provider);
        q.Parameters.AddWithValue(key);
        q.Parameters.AddWithValue(label);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(alerts);
        try { return await q.ExecuteNonQueryAsync(ct)==1; }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.UniqueViolation) { return false; }
    }

    static MediaChannel Channel(NpgsqlDataReader r) => new(r.GetGuid(0),r.GetGuid(1),r.GetString(2),
        r.GetString(3),r.GetString(4),r.GetDateTime(5),r.IsDBNull(6)?null:r.GetDateTime(6),r.IsDBNull(7)?null:r.GetString(7),r.GetBoolean(8));

    internal async Task<List<MediaChannel>> Channels(Guid creator,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            SELECT ch.id,ch.creator_id,ch.provider,ch.channel_key,ch.label,ch.linked_at,ch.checked_at,ch.failure,ch.alerts_enabled
            FROM gc.media_channels ch
            JOIN gc.media_creators c ON ch.creator_id=c.id
            LEFT JOIN gc.external_identities d ON d.provider='discord' AND d.subject=c.discord_id
            LEFT JOIN gc.users u ON u.id=d.user_id
            WHERE c.guild_id=$1 AND c.id=$2 AND ch.disconnected_at IS NULL AND (u.id IS NULL OR u.moderation_state='active')
            ORDER BY ch.provider
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(creator);
        List<MediaChannel> channels=[];
        await using var r=await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) channels.Add(Channel(r));
        return channels;
    }

    internal async Task<bool> Disconnect(Guid channel,MediaActor actor,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH unlinked AS (
                UPDATE gc.media_channels ch SET disconnected_at=now(),label='',channel_key=''
                FROM gc.media_creators c WHERE ch.creator_id=c.id AND c.guild_id=$1 AND ch.id=$2
                AND (c.discord_id=$3 OR $4) AND ch.disconnected_at IS NULL RETURNING ch.id
            ), hidden AS (
                UPDATE gc.media_posts p SET removed_at=now(),title='',announce_at=NULL FROM unlinked
                WHERE p.channel_id=unlinked.id AND p.removed_at IS NULL RETURNING p.alert_id
            ), cleanup AS (
                INSERT INTO gc.media_deletions(channel_id,message_id)
                SELECT s.alerts_id,h.alert_id FROM hidden h JOIN gc.media_spaces s ON s.guild_id=$1
                WHERE h.alert_id IS NOT NULL ON CONFLICT DO NOTHING
            )
            INSERT INTO gc.media_actions(actor,target,action)
            SELECT $5,$2,'disconnect' WHERE EXISTS(SELECT FROM unlinked)
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(channel);
        q.Parameters.AddWithValue(actor.Discord);
        q.Parameters.AddWithValue(actor.Moderate);
        q.Parameters.AddWithValue(actor.User);
        return await q.ExecuteNonQueryAsync(ct)==1;
    }

    // A later role grant must not backfill the suspension or silently resume
    // announcements. The creator explicitly opts in again through Discord.
    internal async Task Pause(Guid creator,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH paused AS (
                UPDATE gc.media_channels ch SET alerts_enabled=false,failure='role'
                FROM gc.media_creators c WHERE ch.creator_id=c.id AND c.guild_id=$1 AND c.id=$2
                    AND ch.disconnected_at IS NULL RETURNING ch.id
            ), stopped AS (
                UPDATE gc.media_posts p SET announce_at=NULL,
                    title=CASE WHEN kind='live' THEN '' ELSE title END,
                    ended_at=CASE WHEN kind='live' THEN now() ELSE ended_at END
                FROM paused WHERE p.channel_id=paused.id AND p.removed_at IS NULL AND p.ended_at IS NULL
                    AND (p.kind='live' OR p.announce_at IS NOT NULL) RETURNING p.alert_id
            )
            INSERT INTO gc.media_deletions(channel_id,message_id)
            SELECT s.alerts_id,p.alert_id FROM stopped p JOIN gc.media_spaces s ON s.guild_id=$1
            WHERE p.alert_id IS NOT NULL ON CONFLICT DO NOTHING
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(creator);
        await q.ExecuteNonQueryAsync(ct);
    }

    internal async Task<MediaChannel?> Claim(CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH due AS (
                SELECT ch.id FROM gc.media_channels ch JOIN gc.media_creators c ON c.id=ch.creator_id
                LEFT JOIN gc.external_identities d ON d.provider='discord' AND d.subject=c.discord_id
                LEFT JOIN gc.users u ON u.id=d.user_id
                WHERE c.guild_id=$1 AND ch.next_check<=now() AND ch.disconnected_at IS NULL
                    AND ch.failure IS DISTINCT FROM 'role'
                    AND u.moderation_state='active'
                ORDER BY ch.next_check LIMIT 1 FOR UPDATE OF ch SKIP LOCKED
            )
            UPDATE gc.media_channels ch SET next_check=now()+interval '3 minutes'
            FROM due WHERE ch.id=due.id
            RETURNING ch.id,creator_id,provider,channel_key,label,linked_at,checked_at,failure,alerts_enabled
            """);
        q.Parameters.AddWithValue(Guild);
        await using var r=await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?Channel(r):null;
    }

    internal async Task Checked(MediaChannel channel,string? error,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            UPDATE gc.media_channels SET checked_at=CASE WHEN $2='' THEN now() ELSE checked_at END,
                failure=nullif($2,''),next_check=now()+CASE WHEN $2<>'' THEN interval '10 minutes'
                    WHEN provider='twitch' THEN interval '2 minutes' ELSE interval '5 minutes' END
            WHERE id=$1 AND failure IS DISTINCT FROM 'role'
            """);
        q.Parameters.AddWithValue(channel.Id);
        q.Parameters.AddWithValue(error??"");
        await q.ExecuteNonQueryAsync(ct);
    }
}

internal static class MediaConnections
{
    internal const string Provider = "gc_media_provider";
    internal static OAuthChallengeProperties Start(MediaActor actor,string provider)
    {
        var props=new OAuthChallengeProperties { Scope=["identify","connections"], RedirectUri="/account.html#media" };
        props.Items[Provider]=provider;
        props.Items["gc_media_user"]=actor.User.ToString();
        return props;
    }

    internal sealed record Choice(string Key,string Name);
    internal sealed record Selection(Guid User,string Provider,Choice[] Choices);

    internal static IEnumerable<Choice> Verified(JsonElement[] connections,string provider)
    {
        foreach (var row in connections)
        {
            if (MediaDiscord.Text(row,"type")!=provider ||
                !row.TryGetProperty("verified",out var verified) || verified.ValueKind!=JsonValueKind.True ||
                row.TryGetProperty("revoked",out var revoked) && revoked.ValueKind==JsonValueKind.True ||
                MediaDiscord.Text(row,"id") is not string key || MediaDiscord.Text(row,"name") is not string name) continue;
            if (provider=="youtube" && Regex.IsMatch(key,@"\AUC[A-Za-z0-9_-]{22}\z") ||
                provider=="twitch" && Regex.IsMatch(key,@"\A[1-9][0-9]{0,19}\z") &&
                Regex.IsMatch(name,@"\A[A-Za-z0-9_]{1,25}\z"))
                yield return new(key,MediaDiscord.Short(name,100));
        }
    }

    // The optional connections grant uses the existing, state-protected callback.
    // Only keep the requested verified channel. No access token or unrelated account is saved.
    internal static async Task Finish(OAuthCreatingTicketContext context,string provider,string subject)
    {
        var http=context.HttpContext;
        var ct=http.RequestAborted;
        var db=http.RequestServices.GetRequiredService<NpgsqlDataSource>();
        var store=http.RequestServices.GetRequiredService<MediaStore>();
        var access=http.RequestServices.GetRequiredService<DiscordDeveloperAccess>();
        context.Properties.RedirectUri="/account.html?mediaError=access#media";
        if (provider is not ("youtube" or "twitch") ||
            !Guid.TryParse(context.Properties.Items["gc_media_user"],out var user) ||
            await Accounts.DiscordIdentity(db,user,ct) is not { } identity || identity.Subject!=subject ||
            await store.Space(ct) is not {} space ||
            !(await access.HasAnyRole(subject,[space.Role],ct,true))) return;
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://discord.com/api/v10/users/@me/connections");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",context.AccessToken);
        using var response=await context.Backchannel.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        var rows=await response.Content.ReadFromJsonAsync<JsonElement[]>(ct)??[];
        var choices=Verified(rows,provider).DistinctBy(x=>x.Key).Take(25).ToArray();
        if (choices.Length==0)
        {
            context.Properties.RedirectUri=$"/account.html?mediaError={provider}#media";
            return;
        }
        var pending=Guid.NewGuid();
        http.RequestServices.GetRequiredService<IMemoryCache>().Set(pending,new Selection(user,provider,choices),TimeSpan.FromMinutes(5));
        context.Properties.RedirectUri=$"/account.html?mediaChoice={pending}#media";
    }
}
