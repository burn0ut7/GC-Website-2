using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Npgsql;

namespace GC.Web;

internal sealed class AdminActionFeed(NpgsqlDataSource db, IHttpClientFactory clients, IConfiguration config,
    ILogger<AdminActionFeed> logger) : BackgroundService
{
    const string ChannelName = "admin-actions";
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

    static HttpClient Client(IHttpClientFactory clients,IConfiguration config)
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
            var channels=await client.GetFromJsonAsync<JsonElement>($"guilds/{guild}/channels",ct);
            var matches=channels.EnumerateArray().Where(c=>c.GetProperty("name").GetString()==ChannelName).ToList();
            if(matches.Count>1) return Results.Conflict(new {error="Multiple channels are named admin-actions."});
            var room=matches.FirstOrDefault();
            if(matches.Count==0)
            {
                using var created=await client.PostAsJsonAsync($"guilds/{guild}/channels",new {
                    name=ChannelName,type=0,topic="Live Global Conflicts game and website admin actions.",
                    permission_overwrites=new[]{
                        new {id=guild,type=0,allow=Read.ToString(),deny=Post.ToString()},
                        new {id=bot,type=1,allow=(Read|Send).ToString(),deny="0"}
                    }
                },ct);
                created.EnsureSuccessStatusCode();
                room=await created.Content.ReadFromJsonAsync<JsonElement>(ct);
            }
            if (!Verified(room,guild,bot))
                return Results.Conflict(new {error="The existing admin-actions channel does not have public read and bot-only write permissions."});
            var id=room.GetProperty("id").GetString()!;
            await using var save=new NpgsqlCommand("""
                INSERT INTO gc.admin_action_channel(guild,channel) VALUES($1,$2)
                ON CONFLICT(guild) DO UPDATE SET channel=excluded.channel
                """,connection,tx);
            save.Parameters.AddWithValue(guild);
            save.Parameters.AddWithValue(id);
            await save.ExecuteNonQueryAsync(ct);
            await using var audit=new NpgsqlCommand("""
                INSERT INTO gc.admin_action_posts(origin,actor,action,target)
                VALUES('Website',$1,$2,'#admin-actions') RETURNING id
                """,connection,tx);
            audit.Parameters.AddWithValue(Actor(http));
            audit.Parameters.AddWithValue(matches.Count==0 ? "Created audit channel" : "Verified audit channel permissions");
            var receipt=(Guid)(await audit.ExecuteScalarAsync(ct))!;
            await tx.CommitAsync(ct);
            return Results.Ok(new {guild,channel=id,receipt});
        }
        catch(HttpRequestException e)
        {
            return Results.Problem($"Discord returned {e.StatusCode}. Check the bot's guild access and Manage Channels permission.",statusCode:502);
        }
    }

    static bool Verified(JsonElement channel,string guild,string bot)
    {
        if(channel.GetProperty("type").GetInt32()!=0) return false;
        bool readable=false,writable=false;
        foreach(var rule in channel.GetProperty("permission_overwrites").EnumerateArray())
        {
            var id=rule.GetProperty("id").GetString();
            var allow=ulong.Parse(rule.GetProperty("allow").GetString()!);
            var deny=ulong.Parse(rule.GetProperty("deny").GetString()!);
            if(id==guild && rule.GetProperty("type").GetInt32()==0) readable=(allow&Read)==Read && (deny&Post)==Post;
            else if(id==bot && rule.GetProperty("type").GetInt32()==1) writable=(allow&Send)==Send;
            else if((allow&Post)!=0 || (deny&Read)!=0) return false;
        }
        return readable && writable;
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
            SELECT p.id,c.channel,p.origin,p.actor,p.action,p.target,p.outcome,p.occurred_at,p.display_summary
            FROM gc.admin_action_posts p CROSS JOIN gc.admin_action_channel c
            WHERE c.guild=$1 AND p.feed_visible AND p.message_id IS NULL AND p.next_attempt<=now()
            ORDER BY p.occurred_at,p.id LIMIT 1 FOR UPDATE OF p SKIP LOCKED
            """,connection,tx);
        query.Parameters.AddWithValue(config["Discord:GuildId"]!);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return false;
        var id=row.GetGuid(0);
        var channel=row.GetString(1);
        // Plain text prevents mention pings and does not require Embed Links.
        string Value(int index,int limit)
        {
            var value=System.Text.RegularExpressions.Regex.Replace(row.GetString(index),@"\s+"," ").Trim();
            return string.Concat(value.EnumerateRunes().Take(limit).Select(r=>r.ToString()));
        }
        var stamp=new DateTimeOffset(row.GetDateTime(7)).ToUnixTimeSeconds();
        var action=row.IsDBNull(8) ? Value(4,100).Replace('-', ' ') : Value(8,120);
        var target=Value(5,280);
        // Entity resources identify the unit or item. The full audit retains engine IDs and coordinates.
        if (row.GetString(4) is "gm-take-control" or "gear-spawn" or "vehicle-spawn")
        {
            var prefab=System.Text.RegularExpressions.Regex.Match(target,@"\bprefab=(?:\{[^}]+\})?([^\s\]]+)");
            if(prefab.Success) target=Path.GetFileNameWithoutExtension(prefab.Groups[1].Value).Replace('_',' ');
        }
        var content=$"**{Value(2,16)} admin action** · <t:{stamp}:f>\nActor: {Value(3,90)}\nAction: {action}\nTarget: {target}\nOutcome: {Value(6,200)}";
        await row.CloseAsync();
        using var client=Client(clients,config);
        using var response=await client.PostAsJsonAsync($"channels/{channel}/messages",new {
            content,allowed_mentions=new {parse=Array.Empty<string>()},nonce=Convert.ToBase64String(id.ToByteArray()),enforce_nonce=true,
            flags=4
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
