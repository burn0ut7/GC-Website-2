using Discord;
using Discord.WebSocket;
using Npgsql;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GC.Web;

internal sealed partial class GameWarnings
{
    // These are receipts for server actions, independent of the manual Arma GM warning command.
    internal sealed record Automatic(Guid Id,bool Ban,Guid Identity,string Player,string Actor,string Context,DateTime At)
    {
        static string Plain(string value,int limit)=>Discord.Format.Sanitize(GameChat.Clean(value,limit)).Replace("@","@\u200b");
        public string Title=>"Ban — "+GameChat.Clean(Player,48).Replace("@","＠")+" — "+Id.ToString("N");

        public object Message()
        {
            var start=Context.IndexOf(" reason=",StringComparison.Ordinal);
            var end=Context.LastIndexOf(" name=",StringComparison.Ordinal);
            var reason=start>=0 && end>start+8 ? Context[(start+8)..end] : "Unavailable";
            var time=new DateTimeOffset(At).ToUnixTimeSeconds();
            var heading=Ban ? "Player ban" : "Player warning — kicked";
            var text=$"**{heading}**\n**Player**  {Plain(Player,80)}\n**Arma UID**  {Identity}\n**Admin**  {Plain(Actor,80)}\n**Reason**  {Plain(reason,256)}\n**When**  <t:{time}:F>";
            if (Ban && Regex.Match(Context,@" duration=(\d+) page=") is { Success:true } match &&
                int.TryParse(match.Groups[1].Value,out var duration))
                text+="\n**Expiry**  "+(duration==0 ? "Permanent" : $"<t:{time+duration}:F>");
            return new {content=text,allowed_mentions=new {parse=Array.Empty<string>()},
                flags=(int)MessageFlags.SuppressEmbeds,nonce="m"+Convert.ToBase64String(Id.ToByteArray()),enforce_nonce=true};
        }
    }

    SocketGuildChannel? BanRoom()
    {
        var rooms=Guild?.Channels.Where(c=>(c is SocketForumChannel || c.GetChannelType()==ChannelType.Text) &&
            string.Concat(c.Name.Where(char.IsLetterOrDigit)).Equals("bans",StringComparison.OrdinalIgnoreCase)).ToArray();
        return rooms is [var room] ? room : null;
    }

    static bool CanThread(SocketGuildChannel room)
    {
        var permissions=room.Guild.CurrentUser.GetPermissions(room);
        return permissions.ViewChannel && permissions.SendMessages &&
            (room is SocketForumChannel || permissions.CreatePublicThreads);
    }

    async Task<object> AutomaticStatus(CancellationToken ct)
    {
        var bans=BanRoom();
        await using var query=db.CreateCommand("""
            SELECT action,count(warning_due),count(warning_message_id)
            FROM gc.admin_action_posts WHERE warning_queued_at IS NOT NULL AND action IN ('player-kick','player-ban')
            GROUP BY action
            """);
        await using var reader=await query.ExecuteReaderAsync(ct);
        var counts=new List<object>();
        while (await reader.ReadAsync(ct))
            counts.Add(new {action=reader.GetString(0),pending=reader.GetInt64(1),posted=reader.GetInt64(2)});
        return new {channel=bans?.Name,type=bans?.GetChannelType().ToString(),canThread=bans!=null && CanThread(bans),counts,
            candidates=Guild?.Channels.Where(c=>c.Name.Contains("ban",StringComparison.OrdinalIgnoreCase) &&
                c is SocketForumChannel or SocketTextChannel && c is not SocketThreadChannel).Select(c=>c.Name).ToArray()};
    }

    async Task<string?> PostAutomatic(Automatic entry,CancellationToken ct)
    {
        using var client=AdminActionFeed.Client(clients,config);
        async Task<string?> Send(string path,object body)
        {
            using var response=await client.PostAsJsonAsync(path,body,ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Automatic moderation delivery {Id} returned {Status}",entry.Id,response.StatusCode);
                return null;
            }
            return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString();
        }

        if (!entry.Ban)
            return Room() is {} warnings && CanPost(warnings)
                ? await Send($"channels/{warnings.Id}/messages",entry.Message()) : null;

        if (BanRoom() is not {} room || !CanThread(room)) return null;
        // Recover a successful create if the HTTP response or database commit was lost.
        var prior=room.Guild.ThreadChannels.FirstOrDefault(t=>t.ParentChannel?.Id==room.Id &&
            t.Owner?.Id==room.Guild.CurrentUser.Id && t.Name.EndsWith(entry.Id.ToString("N"),StringComparison.Ordinal));
        if (prior!=null) return prior.Id.ToString();
        if (room is SocketForumChannel)
            return await Send($"channels/{room.Id}/threads",new {name=entry.Title,message=entry.Message()});
        var starter=await Send($"channels/{room.Id}/messages",entry.Message());
        return starter==null ? null : await Send($"channels/{room.Id}/messages/{starter}/threads",new {name=entry.Title});
    }

    internal static async Task<bool> DeliverAutomatic(NpgsqlDataSource db,
        Func<Automatic,CancellationToken,Task<string?>> post,CancellationToken ct,ILogger? log=null)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        // The ban callback contains the outcome. Its matching submission holds the reason and duration.
        await using var query=new NpgsqlCommand("""
            SELECT p.id,p.action,e.target,gc.named_admin_event(e.server_id,e.mission_id,e.detail::jsonb)->>'targetName',
                coalesce(nullif(request.detail::jsonb->>'actorName',''),p.actor),
                coalesce(request.detail::jsonb->>'detail',e.detail::jsonb->>'detail'),p.occurred_at,p.warning_queued_at
            FROM gc.admin_action_posts p
            JOIN gc.session_events e ON e.server_id=split_part(p.source_key,'/',2)::uuid
                AND e.mission_id=split_part(p.source_key,'/',3)::uuid AND e.sequence=split_part(p.source_key,'/',4)::int
                AND e.event_type='admin'
            LEFT JOIN LATERAL (
                SELECT r.detail FROM gc.session_events r
                WHERE p.action='player-ban' AND (r.server_id,r.mission_id,r.target)=(e.server_id,e.mission_id,e.target)
                    AND r.event_type='admin' AND r.sequence<e.sequence
                    AND r.detail::jsonb->>'detail' LIKE 'player-ban | %'
                    AND substring(r.detail::jsonb->>'detail' FROM ' [|] pending-ban-operation=([0-9]+)$') =
                        substring(e.detail::jsonb->>'detail' FROM '^player-ban [|] operation=([0-9]+) ')
                ORDER BY r.sequence DESC LIMIT 1
            ) request ON true
            WHERE p.origin='Game' AND p.warning_due<=now() AND p.warning_message_id IS NULL
                AND ((p.action='player-kick' AND p.outcome='dispatched-player-kick')
                    OR (p.action='player-ban' AND p.outcome LIKE 'applied apiCode=%'))
            ORDER BY p.warning_due LIMIT 1 FOR UPDATE OF p SKIP LOCKED
            """,connection,tx);
        await using var row=await query.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return false;
        var id=row.GetGuid(0);
        var valid=Guid.TryParse(row.GetString(2),out var uid) && uid!=Guid.Empty;
        var player=row.IsDBNull(3) || string.IsNullOrWhiteSpace(row.GetString(3)) ? uid.ToString() : row.GetString(3);
        var entry=new Automatic(id,row.GetString(1)=="player-ban",uid,player,row.GetString(4),row.GetString(5),row.GetDateTime(6));
        var age=DateTime.UtcNow-row.GetDateTime(7);
        await row.CloseAsync();
        string? receipt=null;
        if (valid && (!entry.Ban || entry.Context.Contains(" reason=") || age>TimeSpan.FromSeconds(30)))
        {
            try { receipt=await post(entry,ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log?.LogWarning("Automatic moderation delivery {Id} failed ({Cause})",id,ex.GetType().Name);
            }
        }
        await using var finish=new NpgsqlCommand("""
            UPDATE gc.admin_action_posts SET warning_message_id=$2,
                warning_due=CASE WHEN $3 THEN now()+interval '30 seconds' END WHERE id=$1
            """,connection,tx);
        finish.Parameters.AddWithValue(id);
        finish.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)receipt??DBNull.Value);
        finish.Parameters.AddWithValue(valid && receipt==null);
        await finish.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
