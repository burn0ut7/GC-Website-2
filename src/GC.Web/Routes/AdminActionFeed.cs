using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace GC.Web;

internal sealed class AdminActionFeed(NpgsqlDataSource db, IHttpClientFactory clients, IConfiguration config,
    ILogger<AdminActionFeed> logger) : BackgroundService
{
    const string ChannelName = "admin-logs";
    const ulong Read = (1UL<<10) | (1UL<<16);
    const ulong Send = 1UL<<11;
    const ulong Post = Send | (1UL<<35) | (1UL<<36) | (1UL<<38);

    internal static string Actor(HttpContext http) => http.User.FindFirstValue("actor") ?? http.User.Identity?.Name ?? "Website operator";

    internal static async Task Record(HttpContext http,string action,string target)
    {
        var source=http.RequestServices.GetRequiredService<NpgsqlDataSource>();
        await using var query=source.CreateCommand("INSERT INTO gc.admin_action_posts(origin,actor,action,target) VALUES ('Website',$1,$2,$3)");
        query.Parameters.AddWithValue(Actor(http));
        query.Parameters.AddWithValue(action);
        query.Parameters.AddWithValue(target);
        await query.ExecuteNonQueryAsync();
    }

    internal static HttpClient Client(IHttpClientFactory clients,IConfiguration config)
    {
        var token=config["Discord:BotToken"];
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Discord bot token is missing.");
        var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",token);
        return client;
    }

    internal static async Task<IResult> Provision(HttpContext http,NpgsqlDataSource db,IHttpClientFactory clients,IConfiguration config,CancellationToken ct)
    {
        if (!ulong.TryParse(config["Discord:GuildId"],out var guildId)) return Results.Problem("Discord guild is unconfigured.");
        var guild=guildId.ToString();
        using var client=Client(clients,config);
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await using var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(741552904)",connection,tx);
        await gate.ExecuteNonQueryAsync(ct);
        try
        {
            var me=await client.GetFromJsonAsync<JsonElement>("users/@me",ct);
            var bot=me.GetProperty("id").GetString()!;
            var roles=await client.GetFromJsonAsync<JsonElement>($"guilds/{guild}/roles",ct);
            var configured=config["Discord:MemberRoleId"];
            var members=roles.EnumerateArray().Where(role => string.IsNullOrWhiteSpace(configured)
                ? string.Equals(role.GetProperty("name").GetString()?.Trim(),"Member",StringComparison.OrdinalIgnoreCase)
                : role.GetProperty("id").GetString()==configured).ToArray();
            if(members.Length!=1) return Results.Conflict(new {error="Cannot uniquely identify the Member role."});
            var member=members[0].GetProperty("id").GetString()!;
            if(member==guild) return Results.Conflict(new {error="The Member role must be distinct from @everyone."});
            var rules=new[]{
                new {id=guild,type=0,allow="0",deny=(Read|Post).ToString()},
                new {id=member,type=0,allow=Read.ToString(),deny=Post.ToString()},
                new {id=bot,type=1,allow=(Read|Send).ToString(),deny="0"}
            };
            await using var lookup=new NpgsqlCommand("SELECT channel FROM gc.admin_action_channel WHERE guild=$1",connection,tx);
            lookup.Parameters.AddWithValue(guild);
            var tracked=await lookup.ExecuteScalarAsync(ct) as string;
            var channels=await client.GetFromJsonAsync<JsonElement>($"guilds/{guild}/channels",ct);
            var categories=channels.EnumerateArray().Where(c=>c.GetProperty("type").GetInt32()==4 &&
                string.Concat(c.GetProperty("name").GetString()!.Where(char.IsLetterOrDigit)).ToLowerInvariant() is "adminpen" or "adminspen").ToArray();
            if(categories.Length!=1) return Results.Conflict(new {error="Cannot uniquely identify the Admin Pen category."});
            var parent=categories[0].GetProperty("id").GetString()!;
            var room=channels.EnumerateArray().FirstOrDefault(c=>c.GetProperty("id").GetString()==tracked);
            var named=channels.EnumerateArray().Where(c=>c.GetProperty("name").GetString()==ChannelName).ToArray();
            if(named.Length>1 || (named.Length==1 && room.ValueKind!=JsonValueKind.Undefined && named[0].GetProperty("id").GetString()!=tracked))
                return Results.Conflict(new {error="Another channel already uses the admin-logs name."});
            if(room.ValueKind==JsonValueKind.Undefined && named.Length==1) room=named[0];
            var action="Verified audit channel permissions";
            if(room.ValueKind==JsonValueKind.Undefined)
            {
                using var created=await client.PostAsJsonAsync($"guilds/{guild}/channels",new {
                    name=ChannelName,type=0,parent_id=parent,topic="Live Global Conflicts game and website admin actions.",permission_overwrites=rules
                },ct);
                created.EnsureSuccessStatusCode();
                room=await created.Content.ReadFromJsonAsync<JsonElement>(ct);
                action="Created audit channel";
            }
            else if(!Verified(room,guild,member,bot,parent))
            {
                if(room.GetProperty("id").GetString()!=tracked || room.GetProperty("type").GetInt32()!=0)
                    return Results.Conflict(new {error="An unmanaged channel already uses the admin-logs name."});
                action=InCategory(room,parent) ? "Updated audit channel permissions" : "Moved audit channel to Admin Pen";
                using var changed=await client.PatchAsJsonAsync($"channels/{tracked}",new {name=ChannelName,parent_id=parent,permission_overwrites=rules},ct);
                changed.EnsureSuccessStatusCode();
                room=await changed.Content.ReadFromJsonAsync<JsonElement>(ct);
            }
            if (!Verified(room,guild,member,bot,parent))
                return Results.Conflict(new {error="Discord did not confirm Admin Pen placement, Member read access and bot-only posting."});
            var id=room.GetProperty("id").GetString()!;
            await using var save=new NpgsqlCommand("""
                INSERT INTO gc.admin_action_channel(guild,channel) VALUES($1,$2)
                ON CONFLICT(guild) DO UPDATE SET channel=excluded.channel
                """,connection,tx);
            save.Parameters.AddWithValue(guild);
            save.Parameters.AddWithValue(id);
            await save.ExecuteNonQueryAsync(ct);
            await using var audit=new NpgsqlCommand("""
                INSERT INTO gc.admin_action_posts(origin,actor,action,target,feed_visible)
                VALUES('Website',$1,$2,$3,$4) RETURNING id
                """,connection,tx);
            audit.Parameters.AddWithValue(Actor(http));
            audit.Parameters.AddWithValue(action);
            audit.Parameters.AddWithValue("#"+ChannelName);
            audit.Parameters.AddWithValue(action!="Verified audit channel permissions");
            var receipt=(Guid)(await audit.ExecuteScalarAsync(ct))!;
            await tx.CommitAsync(ct);
            return Results.Ok(new {guild,channel=id,category=categories[0].GetProperty("name").GetString(),parentId=parent,memberRole=member,action,receipt});
        }
        catch(HttpRequestException e)
        {
            return Results.Problem($"Discord returned {e.StatusCode}. Check the bot's guild access and Manage Channels and Manage Roles permissions.",statusCode:502);
        }
    }

    static bool InCategory(JsonElement channel,string parent) =>
        channel.TryGetProperty("parent_id",out var id) && id.GetString()==parent;

    static bool Verified(JsonElement channel,string guild,string member,string bot,string parent)
    {
        if(!InCategory(channel,parent) || channel.GetProperty("type").GetInt32()!=0 || channel.GetProperty("name").GetString()!=ChannelName) return false;
        var rules=channel.GetProperty("permission_overwrites").EnumerateArray().ToArray();
        bool Matches(string id,int type,ulong allow,ulong deny) => rules.Any(rule=>
            rule.GetProperty("id").GetString()==id && rule.GetProperty("type").GetInt32()==type &&
            ulong.Parse(rule.GetProperty("allow").GetString()!)==allow && ulong.Parse(rule.GetProperty("deny").GetString()!)==deny);
        return rules.Length==3 && Matches(guild,0,0,Read|Post) && Matches(member,0,Read,Post) && Matches(bot,1,Read|Send,0);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!ulong.TryParse(config["Discord:GuildId"],out _) || string.IsNullOrWhiteSpace(config["Discord:BotToken"])) return;
        while (!ct.IsCancellationRequested)
        {
            try { if(await Deliver(ct)) continue; }
            catch(Exception e) when(!ct.IsCancellationRequested) { logger.LogWarning(e,"Could not deliver Discord admin action"); }
            await Task.Delay(TimeSpan.FromSeconds(3),ct);
        }
    }

    private async Task<bool> Deliver(CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await using var query=new NpgsqlCommand("""
            SELECT p.id,c.channel,p.origin,p.actor,p.action,coalesce(m.name,nullif(gc.named_admin_event(e.server_id,e.mission_id,e.detail::jsonb)->>'targetName',''),p.target),p.display_summary
            FROM gc.admin_action_posts p CROSS JOIN gc.admin_action_channel c
            LEFT JOIN gc.session_events e ON p.origin='Game' AND e.server_id=split_part(p.source_key,'/',2)::uuid
                AND e.mission_id=split_part(p.source_key,'/',3)::uuid AND e.sequence=split_part(p.source_key,'/',4)::integer
            LEFT JOIN gc.catalog_missions m ON p.origin='Game' AND p.action='mission-launch'
                AND m.id=substring(p.target FROM '^([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}) ')::uuid
            WHERE c.guild=$1 AND p.feed_visible AND p.message_id IS NULL AND p.next_attempt<=now()
            ORDER BY p.occurred_at,p.id LIMIT 1 FOR UPDATE OF p SKIP LOCKED
            """,connection,tx);
        query.Parameters.AddWithValue(config["Discord:GuildId"]!);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return false;
        var id=row.GetGuid(0);
        var channel=row.GetString(1);
        static string Shorten(string input,int limit)
        {
            var value=Regex.Replace(input,@"\s+"," ").Trim();
            var clipped=string.Concat(value.EnumerateRunes().Take(limit).Select(r=>r.ToString()));
            return clipped.Length<value.Length ? clipped+"…" : clipped;
        }
        static string Escape(string value) => Regex.Replace(value,@"[\\*_`~|<>\[\]]",m=>"\\"+m.Value);
        var code=row.GetString(4);
        var label=row.IsDBNull(6) ? code.Replace('-', ' ') : row.GetString(6);
        if (code is "auto-admin" or "linked-auto-admin") label="Admin access granted";
        var target=row.GetString(5);
        // Entity resources identify the unit or item. The full audit retains engine IDs and coordinates.
        if (code is "gm-take-control" or "gear-spawn" or "vehicle-spawn")
        {
            var prefab=Regex.Match(target,@"\bprefab=(?:\{[^}]+\})?([^\s\]]+)");
            if(prefab.Success) target=Path.GetFileNameWithoutExtension(prefab.Groups[1].Value).Replace('_',' ');
        }
        var subject="**"+Escape(Shorten(row.GetString(3),64))+"**";
        if (row.GetString(2)=="Website") subject="Website · "+subject;
        target=Escape(Shorten(target,100));
        var content=code switch
        {
            "admin-login" => $"{subject} logged in as admin",
            "gm-enter" => $"{subject} entered Game Master",
            "gm-take-control" => $"{subject} took control of {target}",
            "gm-spawn" => $"{subject} spawned {target}",
            "gm-resupply" => $"{subject} resupplied {target}",
            "gm-delete" => $"{subject} deleted {target}",
            "gm-move" => $"{subject} moved {target}",
            "gm-teleport" => $"{subject} teleported {target}",
            "gm-heal" => $"{subject} healed or repaired {target}",
            "session-log" => $"{subject} viewed the mission logs in Admin Tools",
            "mission-launch" => $"{subject} requested a mission change to **{target}** (launch request accepted)",
            "gear-spawn-batch" => $"{subject} spawned {target}",
            _ => $"{subject} · {Escape(Shorten(label,100))} → {target}"
        };
        await row.CloseAsync();
        var accent=code switch
        {
            "admin-login" or "auto-admin" or "linked-auto-admin" or "gm-enter" => 0x579BE6,
            "player-ban" => GameWarnings.BanColor,
            "player-kick" or "player-warn" => GameWarnings.WarningColor,
            "player-unban" => 0xE6A347,
            _ when code.StartsWith("gm-",StringComparison.Ordinal) => 0x4FAD94,
            _ => 0x8692A6
        };
        using var client=Client(clients,config);
        using var response=await client.PostAsJsonAsync($"channels/{channel}/messages",new {
            // Discord draws a separate container even when several messages share the same author.
            components=new[]{new {type=17,accent_color=accent,components=new[]{new {type=10,content}}}},
            flags=1<<15, // IS_COMPONENTS_V2
            allowed_mentions=new {parse=Array.Empty<string>()},nonce=Convert.ToBase64String(id.ToByteArray()),enforce_nonce=true
        },ct);
        string? message=null;
        double delay=60;
        if(response.IsSuccessStatusCode)
            message=(await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString();
        else
        {
            if(response.StatusCode==HttpStatusCode.TooManyRequests)
            {
                var rate=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if(rate.TryGetProperty("retry_after",out var after)) delay=Math.Max(1,after.GetDouble());
            }
            logger.LogWarning("Discord admin action {Id} returned {Status}",id,response.StatusCode);
        }
        await using var update=new NpgsqlCommand("UPDATE gc.admin_action_posts SET message_id=$2,next_attempt=now()+$3*interval '1 second' WHERE id=$1",connection,tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.Add(new NpgsqlParameter {NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Text,Value=(object?)message??DBNull.Value});
        update.Parameters.AddWithValue(delay);
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        if(response.StatusCode==HttpStatusCode.TooManyRequests) await Task.Delay(TimeSpan.FromSeconds(delay),ct);
        return message!=null;
    }
}
