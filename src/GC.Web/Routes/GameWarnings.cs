using Discord;
using Discord.WebSocket;
using GC.Infrastructure;
using Npgsql;
using System.Text.Json;

namespace GC.Web;

// Separate delivery receipt so the general audit log and in-game moderation
// continue independently of Discord warning permissions.
internal sealed partial class GameWarnings(NpgsqlDataSource db, DiscordRoleGateway gateway,
    DiscordDeveloperAccess discord, IConfiguration config, IHttpClientFactory clients, ILogger<GameWarnings> logger) : BackgroundService
{
    internal sealed record Notice(Guid Id,Guid Server,Guid Sender,Guid Recipient,string SenderName,
        string RecipientName,string Reason,DateTime Queued);

    SocketGuild? Guild => gateway.PollGuild is { Id: GameChat.Guild } guild ? guild : null;

    SocketTextChannel? Room()
    {
        var rooms=Guild?.TextChannels.Where(c=>c.GetChannelType()==ChannelType.Text &&
            string.Concat(c.Name.Where(char.IsLetterOrDigit)).Equals("warnings",StringComparison.OrdinalIgnoreCase)).ToArray();
        return rooms is [var room] ? room : null;
    }

    string? GmRole()
    {
        var pin=config["Discord:GameMasterRoleId"];
        var roles=Guild?.Roles.Where(r=>r.Name.Trim().Equals("Arma GM",StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(pin) || r.Id.ToString()==pin)).ToArray();
        return roles is [var role] ? role.Id.ToString() : null;
    }

    static bool CanPost(SocketTextChannel room) =>
        room.Guild.CurrentUser.GetPermissions(room) is { ViewChannel:true, SendMessages:true };

    internal async Task<object> Status(CancellationToken ct)
    {
        var channel=Room();
        var gm=GmRole();
        // Exercise the same fresh role lookup without publishing a synthetic warning.
        bool? gmConfirmed=null,nonGmExcluded=null;
        if (gm!=null && Guild is {HasAllMembers:true} guild)
        {
            var users=guild.Users.Where(u=>!u.IsBot);
            var positive=users.FirstOrDefault(u=>u.Roles.Any(r=>r.Id.ToString()==gm));
            var negative=users.FirstOrDefault(u=>u.Roles.All(r=>r.Id.ToString()!=gm));
            if (positive!=null) gmConfirmed=(await discord.ReadRoles(positive.Id.ToString(),ct))?.Contains(gm);
            if (negative!=null) nonGmExcluded=!(await discord.ReadRoles(negative.Id.ToString(),ct))?.Contains(gm);
        }
        await using var query=db.CreateCommand("""
            SELECT count(*) FILTER(WHERE warning_due IS NOT NULL),count(warning_message_id),
                EXISTS(SELECT FROM gc.game_identity_observations WHERE from_game_server)
            FROM gc.admin_action_posts WHERE warning_queued_at IS NOT NULL AND action='player-warn'
            """);
        await using var row=await query.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return new {channel=channel?.Name,channelId=channel?.Id.ToString(),armaGm=gm!=null,
            canPost=channel!=null && CanPost(channel),pending=row.GetInt64(0),posted=row.GetInt64(1),
            gmConfirmed,nonGmExcluded,serverIdentities=row.GetBoolean(2),automatic=await AutomaticStatus(ct),
            candidates=Guild?.TextChannels.Where(c=>c.Name.Contains("warn",StringComparison.OrdinalIgnoreCase))
                .Select(c=>new {c.Name,id=c.Id.ToString()}).ToArray()};
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var automatic=Guild!=null && await DeliverAutomatic(db,PostAutomatic,ct,logger);
                if (Room() is {} room && CanPost(room) && GmRole() is {} role &&
                    await Deliver(db,role,discord.ReadRoles,async (notice,subject,recipient,token)=>{
                        if (Room()?.Id!=room.Id || GmRole()!=role || !CanPost(room)) return null;
                        using var client=AdminActionFeed.Client(clients,config);
                        using var response=await client.PostAsJsonAsync($"channels/{room.Id}/messages",
                            Payload(notice,subject,recipient),token);
                        if (!response.IsSuccessStatusCode) return null;
                        return (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("id").GetString();
                    },ct)) continue;
                if (automatic) continue;
                if (Guild!=null) await CleanBanTitles(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Discord warning delivery failed ({Cause})",e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(4),ct);
        }
    }

    static string Plain(string value,int limit)=>Discord.Format.Sanitize(GameChat.Clean(value,limit)).Replace("@","@\u200b");

    // Discord persists component IDs on the starter message. Use distinct nonzero IDs for retry matching.
    static (int box,int text) CardIds(Guid key)
    {
        var bytes=key.ToByteArray();
        return ((BitConverter.ToInt32(bytes,0)&0x3fffffff)|1,(BitConverter.ToInt32(bytes,8)&0x3fffffff)|0x40000000);
    }

    internal static bool MatchesCard(JsonElement message,Guid key)
    {
        var (box,text)=CardIds(key);
        return message.TryGetProperty("components",out var cards) && cards.GetArrayLength()==1 &&
            cards[0].TryGetProperty("id",out var outer) && outer.GetInt32()==box &&
            cards[0].TryGetProperty("components",out var parts) && parts.GetArrayLength()==1 &&
            parts[0].TryGetProperty("id",out var inner) && inner.GetInt32()==text;
    }

    static object Card(Guid key,string prefix,bool ban,string heading,string label,string player,string? recipient,string details)
    {
        // Only a verified recipient may ping, even if a name or reason contains mentions.
        if (!ulong.TryParse(recipient,out var id) || id==0 || id.ToString()!=recipient) recipient=null;
        var mention=recipient==null ? "" : $" (<@{recipient}>)";
        var content=$"**{heading}**\n**{label}**  {Plain(player,80)}{mention}\n{details}";
        var (box,text)=CardIds(key);
        return new {
            components=new[]{new {type=17,id=box,accent_color=ban ? BanColor : WarningColor,components=new[]{new {type=10,id=text,content}}}},
            flags=1<<15, // IS_COMPONENTS_V2
            allowed_mentions=new {parse=Array.Empty<string>(),users=recipient==null ? Array.Empty<string>() : [recipient]},
            nonce=prefix+Convert.ToBase64String(key.ToByteArray()),enforce_nonce=true
        };
    }

    internal const int BanColor=0xED4245, WarningColor=0xF58B32;

    internal static object Payload(Notice n,string sender,string? recipient) =>
        Card(n.Id,"w",false,"Player warning","Recipient",n.RecipientName,recipient,
            $"**Arma GM**  {Plain(n.SenderName,80)} (<@{sender}>)\n**Reason**  {Plain(n.Reason,256)}");

    static async Task<string?> Subject(NpgsqlConnection connection,NpgsqlTransaction tx,Guid identity,Guid server,DateTime queued,CancellationToken ct)
    {
        await using var link=new NpgsqlCommand("""
            SELECT d.subject FROM gc.verified_game_identities v
            JOIN gc.game_identity_observations o USING(identity,steam_id)
            JOIN gc.external_identities s ON s.provider='steam' AND s.subject=v.steam_id
            JOIN gc.external_identities d ON d.provider='discord' AND d.user_id=s.user_id
            WHERE v.identity=$1 AND o.server_id=$2 AND o.from_game_server
              AND s.linked_at<=$3 AND d.linked_at<=$3
            """,connection,tx);
        link.Parameters.AddWithValue(identity);
        link.Parameters.AddWithValue(server);
        link.Parameters.AddWithValue(queued);
        return await link.ExecuteScalarAsync(ct) as string;
    }

    internal static async Task<bool> Deliver(NpgsqlDataSource db,string gm,
        Func<string,CancellationToken,Task<HashSet<string>?>> readRoles,
        Func<Notice,string,string?,CancellationToken,Task<string?>> post,CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await using var query=new NpgsqlCommand("""
            SELECT p.id,p.warning_queued_at,e.server_id,e.actor,e.target,e.detail::jsonb->>'actorName',
                   gc.named_admin_event(e.server_id,e.mission_id,e.detail::jsonb)->>'targetName',e.detail::jsonb->>'detail'
            FROM gc.admin_action_posts p
            LEFT JOIN gc.session_events e ON e.event_type='admin'
                AND e.server_id=split_part(p.source_key,'/',2)::uuid
                AND e.mission_id=split_part(p.source_key,'/',3)::uuid
                AND e.sequence=split_part(p.source_key,'/',4)::int
            WHERE p.warning_due<=now() AND p.warning_message_id IS NULL AND p.origin='Game'
                AND p.action='player-warn' AND p.outcome='Warning dispatched.'
            ORDER BY p.warning_due LIMIT 1 FOR UPDATE OF p SKIP LOCKED
            """,connection,tx);
        await using var row=await query.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return false;
        var id=row.GetGuid(0);
        var queued=row.GetDateTime(1);
        string Field(int i)=>row.IsDBNull(i) ? "" : row.GetString(i);
        const string prefix="player-warn | ",suffix=" | Warning dispatched.";
        var detail=Field(7);
        Notice? notice=null;
        if (detail.StartsWith(prefix,StringComparison.Ordinal) && detail.EndsWith(suffix,StringComparison.Ordinal)
            && detail.Length>prefix.Length+suffix.Length &&
            Guid.TryParse(Field(3),out var actor) && actor!=Guid.Empty &&
            Guid.TryParse(Field(4),out var target) && target!=Guid.Empty)
            notice=new(id,row.GetGuid(2),actor,target,Field(5),Field(6),detail[prefix.Length..^suffix.Length],queued);
        await row.CloseAsync();

        // Stats can arrive after the warning. Never grant permission from a name,
        // an admin login, an imported player record or the recipient's roles.
        Task<string?> Linked(Guid identity)=>Subject(connection,tx,identity,notice!.Server,queued,ct);

        string? message=null;
        bool retry=false;
        if (notice!=null && DateTime.UtcNow-queued<TimeSpan.FromMinutes(5) &&
            !string.IsNullOrWhiteSpace(notice.Reason) && !string.IsNullOrWhiteSpace(notice.SenderName) &&
            !string.IsNullOrWhiteSpace(notice.RecipientName) && !Guid.TryParse(notice.RecipientName,out _))
        {
            var subject=await Linked(notice.Sender);
            var roles=subject==null ? null : await readRoles(subject,ct);
            if (roles==null) retry=true;
            else if (roles.Contains(gm) && await Linked(notice.Sender)==subject)
            {
                message=await post(notice,subject!,await Linked(notice.Recipient),ct);
                retry=message==null;
            }
        }
        await using var finish=new NpgsqlCommand("""
            UPDATE gc.admin_action_posts SET warning_message_id=$2,
                warning_due=CASE WHEN $3 THEN now()+interval '15 seconds' END WHERE id=$1
            """,connection,tx);
        finish.Parameters.AddWithValue(id);
        finish.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)message??DBNull.Value);
        finish.Parameters.AddWithValue(retry);
        await finish.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
