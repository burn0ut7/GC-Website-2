using System.Net;
using System.Text.Json;
using Discord;
using Npgsql;

namespace GC.Web;

// Only the owner-requested #media in the production guild may replace the
// original setup's channel. Never import earlier conversation or
// recreate the channel's permission list.
internal static class MediaRooms
{
    const ulong Read=(1UL<<10)|(1UL<<16);
    const ulong Commands=1UL<<31, Manage=1UL<<13;
    internal const ulong Moderate=Read|Manage|Commands;
    internal const ulong Publish=Read|(1UL<<11)|(1UL<<15)|Commands;
    internal const ulong Bot=Read|(1UL<<11)|Manage|(1UL<<14);
    internal const ulong NoPosting=(1UL<<11)|(1UL<<15)|(1UL<<38)|(1UL<<35)|(1UL<<36);
    internal const string OriginalTopic="Photos and videos posted here appear publicly on new.globalconflicts.net/media · /media or Apps → Tag mission";
    internal const string Notice="Media role uploads appear publicly on new.globalconflicts.net/media · /media or Apps → Tag mission";

    internal static string Topic(string? topic) => string.IsNullOrWhiteSpace(topic)?Notice:
        topic.Contains(Notice,StringComparison.Ordinal)?topic:topic.TrimEnd()+"\n"+Notice;

    internal static (ulong Allow,ulong Deny) Override(JsonElement room,string id,int type)
    {
        var row=room.GetProperty("permission_overwrites").EnumerateArray().SingleOrDefault(r=>
            r.GetProperty("type").GetInt32()==type && MediaDiscord.Text(r,"id")==id);
        return row.ValueKind==JsonValueKind.Undefined?(0,0):
            (ulong.Parse(MediaDiscord.Text(row,"allow")!),ulong.Parse(MediaDiscord.Text(row,"deny")!));
    }

    internal static (ulong Allow,ulong Deny) Grant((ulong Allow,ulong Deny) before,ulong required) =>
        (before.Allow|required,before.Deny & ~required);

    internal static bool Has(JsonElement room,string id,int type,ulong required)
    {
        var rule=Override(room,id,type);
        return rule==Grant(rule,required);
    }

    internal static async Task Ensure(HttpClient client,JsonElement room,string id,int type,ulong required,CancellationToken ct)
    {
        var current=Override(room,id,type);
        var granted=Grant(current,required);
        if (current==granted) return;
        var channel=MediaDiscord.Text(room,"id");
        using var response=await client.PutAsJsonAsync($"channels/{channel}/permissions/{id}",
            new {type,allow=granted.Allow.ToString(),deny=granted.Deny.ToString()},ct);
        response.EnsureSuccessStatusCode();
    }

    internal static async Task<JsonElement?> ReadRoom(HttpClient client,string id,CancellationToken ct)
    {
        using var result=await client.GetAsync($"channels/{id}",ct);
        var row=await result.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (result.StatusCode==HttpStatusCode.NotFound && row.TryGetProperty("code",out var code) &&
            code.GetInt32()==10003) return null;
        result.EnsureSuccessStatusCode();
        if (MediaDiscord.Text(row,"guild_id")!=GameChat.Guild.ToString() || MediaDiscord.Text(row,"id")!=id)
            throw new InvalidDataException("Unexpected media channel");
        return row;
    }

    // The only eligible deletion target is the exact channel we created on
    // initial setup. Verify ownership, the original topic, and actual message
    // history immediately before removal. Never delete a channel by name.
    internal static async Task<bool> EmptyOriginal(HttpClient client,MediaSpace pinned,string id,CancellationToken ct)
    {
        if (await ReadRoom(client,id,ct) is not {} room) return true;
        if (MediaDiscord.Text(room,"name")!="gc-media" || MediaDiscord.Text(room,"topic")!=OriginalTopic ||
            room.GetProperty("type").GetInt32()!=0 || Override(room,pinned.Guild,0)!=(Read,NoPosting) ||
            Override(room,pinned.Role,0)!=(Publish,0UL)) return false;
        var messages=await client.GetFromJsonAsync<JsonElement[]>($"channels/{id}/messages?limit=1",ct);
        return messages is {Length:0};
    }

    internal static async Task<bool> Switch(NpgsqlDataSource db,MediaSpace current,string target,
        DateTimeOffset start,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            UPDATE gc.media_spaces s SET channel_id=$3,after_message=$4,retired_channel_id=s.channel_id
            WHERE s.guild_id=$1 AND s.channel_id=$2 AND s.retired_channel_id IS NULL AND $2<>$3
                AND NOT EXISTS (SELECT FROM gc.media_creators c JOIN gc.media_posts p ON p.creator_id=c.id
                    WHERE c.guild_id=s.guild_id AND p.provider='discord' AND p.removed_at IS NULL)
                AND NOT EXISTS (SELECT FROM gc.media_deletions d WHERE d.channel_id=$2)
            """);
        q.Parameters.AddWithValue(current.Guild);
        q.Parameters.AddWithValue(current.Uploads);
        q.Parameters.AddWithValue(target);
        q.Parameters.AddWithValue(SnowflakeUtils.ToSnowflake(start).ToString());
        return await q.ExecuteNonQueryAsync(ct)==1;
    }

    internal static async Task<string?> Retired(NpgsqlDataSource db,string guild,CancellationToken ct)
    {
        await using var q=db.CreateCommand("SELECT retired_channel_id FROM gc.media_spaces WHERE guild_id=$1");
        q.Parameters.AddWithValue(guild);
        return await q.ExecuteScalarAsync(ct) as string;
    }

    internal static async Task<bool> Retire(HttpClient client,NpgsqlDataSource db,MediaSpace current,CancellationToken ct)
    {
        if (await Retired(db,current.Guild,ct) is not {} id) return true;
        if (id==current.Uploads || id==current.Alerts || !await EmptyOriginal(client,current,id,ct)) return false;
        if (await ReadRoom(client,id,ct) is not null)
        {
            using var result=await client.DeleteAsync($"channels/{id}",ct);
            result.EnsureSuccessStatusCode();
            if (await ReadRoom(client,id,ct) is not null) return false;
        }
        await using var q=db.CreateCommand("""
            UPDATE gc.media_spaces SET retired_channel_id=NULL WHERE guild_id=$1 AND retired_channel_id=$2 AND channel_id=$3
            """);
        q.Parameters.AddWithValue(current.Guild);
        q.Parameters.AddWithValue(id);
        q.Parameters.AddWithValue(current.Uploads);
        return await q.ExecuteNonQueryAsync(ct)==1;
    }
}
