using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace GC.Web;

internal sealed class MediaDiscord(MediaStore store, NpgsqlDataSource db, IConfiguration config,
    IHttpClientFactory clients, DiscordDeveloperAccess access, IMemoryCache cache, GameChat chat, ILogger<MediaDiscord> logger)
{
    internal sealed record File(string Id, string Kind, string Title, string Url, DateTimeOffset Expiry);
    internal sealed record Upload(string Message, string Author, string Name, DateTime Posted, File[] Files);
    public MediaSpace? Current { get; private set; }
    readonly SemaphoreSlim[] reads = Enumerable.Range(0,8).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    internal HttpClient Bot()
    {
        var client = clients.CreateClient("discord-media");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        return client;
    }

    internal static string? Text(JsonElement item,string field) =>
        item.TryGetProperty(field,out var value) && value.ValueKind==JsonValueKind.String ? value.GetString() : null;

    internal static string Short(string value, int length)
    {
        value = value.Replace('\0',' ').Replace('\r',' ').Replace('\n',' ').Trim();
        if (value.Length<=length) return value;
        return value[..(char.IsHighSurrogate(value[length-1])?length-1:length)];
    }

    internal static Upload? Parse(JsonElement msg, string channel)
    {
        if (Text(msg,"channel_id")!=channel || !ulong.TryParse(Text(msg,"id"),out var message) ||
            msg.TryGetProperty("webhook_id",out _) || !msg.TryGetProperty("author",out var author) ||
            author.TryGetProperty("bot",out var bot) && bot.ValueKind==JsonValueKind.True ||
            !ulong.TryParse(Text(author,"id"),out var user) || !msg.TryGetProperty("attachments",out var attachments))
            return null;
        List<File> files = [];
        foreach (var a in attachments.EnumerateArray())
        {
            var name=Text(a,"filename") ?? "";
            if (name.StartsWith("SPOILER_",StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(Text(a,"id"),out var id) ||
                !Uri.TryCreate(Text(a,"url"),UriKind.Absolute,out var url) ||
                url.Scheme!="https" || url.Host!="cdn.discordapp.com" || !url.IsDefaultPort || url.UserInfo.Length!=0 ||
                !url.AbsolutePath.StartsWith($"/attachments/{channel}/{id}/",StringComparison.Ordinal)) continue;
            var type = Text(a,"content_type")?.Split(';')[0].Trim().ToLowerInvariant();
            var kind = (type, Path.GetExtension(name).ToLowerInvariant()) switch
            {
                ("image/jpeg",".jpg" or ".jpeg") or ("image/png",".png") or ("image/webp",".webp")
                    or ("image/gif",".gif") or ("image/avif",".avif") => "photo",
                ("video/mp4",".mp4" or ".m4v") or ("video/webm",".webm") or ("video/quicktime",".mov") => "video",
                _ => null
            };
            if (kind is null) continue;
            var query=QueryHelpers.ParseQuery(url.Query);
            if (!long.TryParse(query["ex"],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var ex) ||
                ex<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+30 || ex>253402300799 ||
                string.IsNullOrEmpty(query["hm"])) continue;
            files.Add(new(id.ToString(),kind,Short(Text(a,"description")??"",240),url.AbsoluteUri,
                DateTimeOffset.FromUnixTimeSeconds(ex)));
        }
        var display = msg.TryGetProperty("member",out var member) && member.ValueKind==JsonValueKind.Object
            ? Text(member,"nick") : null;
        return new(message.ToString(),user.ToString(),Short(display??Text(author,"global_name")??Text(author,"username")??"GC",80),
            Discord.SnowflakeUtils.FromSnowflake(message).UtcDateTime,files.ToArray());
    }

    internal async Task Load(CancellationToken ct) => Current=await store.Space(ct);

    internal async Task Receive(Upload upload, MediaSpace space, CancellationToken ct)
    {
        if (upload.Files.Length==0) return;
        var assigned = await access.ReadRoles(upload.Author,ct) ?? throw new HttpRequestException("Discord role check failed");
        if (!assigned.Contains(space.Role) || await store.Creator(upload.Author,upload.Name,ct) is not Guid creator) return;
        await using var q = db.CreateCommand("""
            INSERT INTO gc.media_posts(creator_id,provider,remote_id,message_id,kind,title,published_at,mission_id,hidden_at)
            SELECT $1,'discord',f.id,$2,f.kind,f.title,$3,
                (SELECT mission_id FROM gc.media_posts WHERE message_id=$2 AND removed_at IS NULL LIMIT 1),
                (SELECT max(hidden_at) FROM gc.media_posts WHERE message_id=$2 AND removed_at IS NULL)
            FROM unnest($4::text[],$5::text[],$6::text[]) f(id,kind,title)
            WHERE NOT EXISTS(SELECT FROM gc.media_posts WHERE message_id=$2 AND removed_at IS NOT NULL)
              AND EXISTS(SELECT FROM gc.media_spaces WHERE guild_id=$7 AND channel_id=$8
                         AND after_message::numeric<$2::numeric)
            ON CONFLICT(provider,remote_id) DO NOTHING
            """);
        q.Parameters.AddWithValue(creator);
        q.Parameters.AddWithValue(upload.Message);
        q.Parameters.AddWithValue(upload.Posted);
        q.Parameters.AddWithValue(upload.Files.Select(f=>f.Id).ToArray());
        q.Parameters.AddWithValue(upload.Files.Select(f=>f.Kind).ToArray());
        q.Parameters.AddWithValue(upload.Files.Select(f=>f.Title).ToArray());
        q.Parameters.AddWithValue(space.Guild);
        q.Parameters.AddWithValue(space.Uploads);
        await q.ExecuteNonQueryAsync(ct);
        Remember(upload);
    }

    void Remember(Upload upload)
    {
        cache.Remove("media:"+upload.Message);
        if (upload.Files.Length==0) return;
        var ttl=upload.Files.Min(f=>f.Expiry)-DateTimeOffset.UtcNow-TimeSpan.FromSeconds(30);
        if (ttl>TimeSpan.Zero) cache.Set("media:"+upload.Message,upload,TimeSpan.FromSeconds(Math.Min(180,ttl.TotalSeconds)));
    }

    // Authoritative message snapshots also reconcile removed attachments and missed delete events.
    internal async Task Reconcile(string message, Upload? upload, CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            UPDATE gc.media_posts p SET verified_at=now(),
                removed_at=CASE WHEN remote_id=ANY($3) THEN NULL ELSE now() END,
                caption=CASE WHEN remote_id=ANY($3) THEN caption END,
                title=coalesce((SELECT f.title FROM unnest($3::text[],$4::text[]) f(id,title) WHERE f.id=p.remote_id),'')
            FROM gc.media_creators c WHERE p.creator_id=c.id AND c.guild_id=$1
                AND p.message_id=$2 AND p.removed_at IS NULL
            """);
        q.Parameters.AddWithValue(store.Guild);
        q.Parameters.AddWithValue(message);
        q.Parameters.AddWithValue(upload?.Files.Select(f=>f.Id).ToArray() ?? []);
        q.Parameters.AddWithValue(upload?.Files.Select(f=>f.Title).ToArray() ?? []);
        await q.ExecuteNonQueryAsync(ct);
        if (upload is null) cache.Remove("media:"+message);
        else Remember(upload);
    }

    async Task<Upload?> Fetch(MediaSpace space,string message,CancellationToken ct)
    {
        // Missing privileged intent can look exactly like a removed attachment.
        if (space.Guild==GameChat.Guild.ToString() && !chat.ContentEnabled)
            throw new InvalidOperationException("Message content unavailable");
        using var client=Bot();
        using var response=await GetMessage(client,$"channels/{space.Uploads}/messages/{message}",ct);
        var json=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (response.StatusCode==HttpStatusCode.NotFound && json.TryGetProperty("code",out var code) && code.GetInt32()==10008)
        {
            await Reconcile(message,null,ct);
            return null;
        }
        response.EnsureSuccessStatusCode();
        var upload=Parse(json,space.Uploads);
        if (upload?.Message!=message) throw new InvalidDataException("Unexpected Discord message");
        await Reconcile(message,upload,ct);
        return upload;
    }

    static async Task<HttpResponseMessage> GetMessage(HttpClient client,string path,CancellationToken ct)
    {
        for (var attempt=0; ;attempt++)
        {
            var response=await client.GetAsync(path,ct);
            if (response.StatusCode!=HttpStatusCode.TooManyRequests || attempt>=2) return response;
            using (response)
            {
                var details=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                var delay=details.TryGetProperty("retry_after",out var retry) && retry.TryGetDouble(out var value)
                    ? Math.Max(.1,value) : 1;
                if (delay>5) throw new HttpRequestException("Discord throttled media access");
                await Task.Delay(TimeSpan.FromSeconds(delay),ct);
            }
        }
    }

    internal async Task<IResult> Attachment(Guid id, CancellationToken ct)
    {
        // Check visibility on every request, even when a recently signed CDN URL is cached.
        await using var q=db.CreateCommand("""
            SELECT message_id,remote_id,discord_id FROM gc.media_gallery
            WHERE guild_id=$1 AND id=$2 AND provider='discord'
            """);
        q.Parameters.AddWithValue(store.Guild);
        q.Parameters.AddWithValue(id);
        string message,attachment,author;
        await using (var r=await q.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return Results.NotFound();
            message=r.GetString(0); attachment=r.GetString(1); author=r.GetString(2);
        }
        var space=Current ?? await store.Space(ct);
        if (space is null) return Results.NotFound();
        var gate=reads[ulong.Parse(message)%8];
        await gate.WaitAsync(ct);
        try
        {
            if (!cache.TryGetValue<Upload>("media:"+message,out var upload))
                upload=await Fetch(space,message,ct);
            var file=upload?.Files.FirstOrDefault(f=>f.Id==attachment);
            return file is not null && upload!.Author==author ? Results.Redirect(file.Url) : Results.NotFound();
        }
        catch(Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Media file unavailable ({Cause})",ex.GetType().Name);
            return Results.StatusCode(503);
        }
        finally { gate.Release(); }
    }

    internal void Changed(ulong channel, ulong message, bool deleted, CancellationToken ct)
    {
        if (Current is {} space && space.Uploads==channel.ToString())
            _=Handle(space,message.ToString(),deleted,ct);
    }

    async Task Handle(MediaSpace space,string message,bool deleted,CancellationToken ct)
    {
        try { await Update(space,message,deleted,true,ct); }
        catch(Exception ex) when (!ct.IsCancellationRequested)
        { logger.LogWarning("Discord media change deferred ({Cause})",ex.GetType().Name); }
    }

    // A message command can arrive before the attachment gateway event.
    internal async Task CatchPost(MediaSpace space,string message,CancellationToken ct)
    {
        if (ulong.Parse(message)>ulong.Parse(space.After))
            await Update(space,message,false,true,ct);
    }

    // Gateway updates, history, and expiring CDN reads must agree on the
    // latest state if a message is deleted while its author is being checked.
    async Task Update(MediaSpace space,string message,bool deleted,bool intake,CancellationToken ct)
    {
        var gate=reads[ulong.Parse(message)%8];
        await gate.WaitAsync(ct);
        try
        {
            if (deleted) { await Reconcile(message,null,ct); return; }
            var upload=await Fetch(space,message,ct);
            if (intake && upload is not null && ulong.Parse(message)>ulong.Parse(space.After))
                await Receive(upload,space,ct);
        }
        finally { gate.Release(); }
    }

    internal async Task CatchUp(MediaSpace space,CancellationToken ct)
    {
        using var client=Bot();
        var messages=await client.GetFromJsonAsync<JsonElement[]>(
            $"channels/{space.Uploads}/messages?limit=100&after={space.After}",ct) ?? [];
        var cursor=ulong.Parse(space.After);
        foreach (var item in messages.OrderBy(m=>ulong.Parse(Text(m,"id")!)))
        {
            var id=ulong.Parse(Text(item,"id")!);
            if (id<=cursor) continue;
            if (Parse(item,space.Uploads) is {Files.Length:>0} upload)
            {
                // Use the current snapshot, never a stale message from a history page.
                await Update(space,upload.Message,false,true,ct);
            }
            cursor=id;
        }
        if (cursor.ToString()!=space.After)
        {
            await using var q=db.CreateCommand("""
                UPDATE gc.media_spaces SET after_message=$3 WHERE guild_id=$1 AND after_message=$2
                """);
            q.Parameters.AddWithValue(space.Guild);
            q.Parameters.AddWithValue(space.After);
            q.Parameters.AddWithValue(cursor.ToString());
            await q.ExecuteNonQueryAsync(ct);
        }
        await using var next=db.CreateCommand("""
            SELECT message_id FROM gc.media_gallery WHERE guild_id=$1 AND provider='discord'
                AND verified_at < now()-interval '12 hours' ORDER BY verified_at LIMIT 1
            """);
        next.Parameters.AddWithValue(space.Guild);
        if (await next.ExecuteScalarAsync(ct) is string old) await Update(space,old,false,false,ct);
    }

    internal async Task<bool> Revoke(MediaSpace space, string discord, CancellationToken ct)
    {
        using var client=Bot();
        client.DefaultRequestHeaders.Add("X-Audit-Log-Reason","GC%20media%20moderation");
        using var response=await client.DeleteAsync($"guilds/{space.Guild}/members/{discord}/roles/{space.Role}",ct);
        return response.IsSuccessStatusCode;
    }

    internal async Task Clean(MediaSpace space,CancellationToken ct)
    {
        using var client=Bot();
        for (var i=0;i<10;i++)
        {
            await using var q=db.CreateCommand("""
                WITH pending AS (SELECT channel_id,message_id FROM gc.media_deletions
                    WHERE channel_id IN ($1,$2) AND retry_at<=now() ORDER BY retry_at LIMIT 1 FOR UPDATE SKIP LOCKED)
                UPDATE gc.media_deletions d SET retry_at=now()+interval '1 minute' FROM pending p
                WHERE d.message_id=p.message_id AND d.channel_id=p.channel_id RETURNING d.channel_id,d.message_id
                """);
            q.Parameters.AddWithValue(space.Uploads);
            q.Parameters.AddWithValue(space.Alerts);
            string channel,message;
            await using (var r=await q.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) break;
                channel=r.GetString(0); message=r.GetString(1);
            }
            using var response=await client.DeleteAsync($"channels/{channel}/messages/{message}",ct);
            if (response.StatusCode!=HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
            await using var done=db.CreateCommand("DELETE FROM gc.media_deletions WHERE channel_id=$1 AND message_id=$2");
            done.Parameters.AddWithValue(channel);
            done.Parameters.AddWithValue(message);
            await done.ExecuteNonQueryAsync(ct);
        }
    }
}
