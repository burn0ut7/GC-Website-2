using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Npgsql;

namespace GC.Web;

public sealed class MissionAarPosts(NpgsqlDataSource db, IHttpClientFactory clients, IConfiguration config,
    ILogger<MissionAarPosts> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await DeliverNext(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            { logger.LogWarning(error, "Discord mission post queue is unavailable"); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task DeliverNext(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Only one website instance may resolve or create the daily forum thread at a time.
        await using var gate = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(741552903)", connection, tx);
        if (!Equals(await gate.ExecuteScalarAsync(ct), true)) return;
        await using var query = new NpgsqlCommand("""
            SELECT r.request_id,r.catalog_id,r.aar_day,m.name,m.author,left(m.description,200),r.requested_at,
                   coalesce(p.display_name,i.display_name,'Mission admin'),r.aar_attempts
            FROM gc.mission_launch_requests r JOIN gc.catalog_missions m ON m.id=r.catalog_id
            LEFT JOIN gc.external_identities i ON i.provider='discord' AND 'website:'||i.user_id::text=r.requester_identity
            LEFT JOIN gc.account_preferences p ON p.user_id=i.user_id
            WHERE r.aar_status='pending' AND r.status='completed' AND r.aar_next_attempt<=now()
            ORDER BY r.requested_at LIMIT 1 FOR UPDATE OF r
            """, connection, tx);
        await using var row = await query.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return;
        var request = row.GetGuid(0);
        var mission = row.GetGuid(1);
        var day = row.GetFieldValue<DateOnly>(2);
        var title = day.ToString("dddd, dd/MM/yyyy", CultureInfo.InvariantCulture);
        var timestamp = new DateTimeOffset(row.GetDateTime(6)).ToUnixTimeSeconds();
        var description = $"**{row.GetString(3)}**\nMission by {row.GetString(4)}\n{row.GetString(5)}\n[View mission](https://new.globalconflicts.net/missions?id={mission})\nLoaded by {row.GetString(7)} • <t:{timestamp}:t>";
        var attempts = row.GetInt32(8) + 1;
        await row.CloseAsync();

        using var client = clients.CreateClient("discord-aar");
        string? channel = null, thread = null, message = null;
        var status = "posted";
        try
        {
            var token = config["Discord:BotToken"];
            if (string.IsNullOrWhiteSpace(token) || !ulong.TryParse(config["Discord:GuildId"], out var guild))
                throw new InvalidOperationException("Discord guild and bot credentials are required.");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", token);
            var channels = await Send(client, $"guilds/{guild}/channels", null, ct);
            var configured = config["Discord:AarChannelId"];
            channel = channels.EnumerateArray().Where(c => c.GetProperty("type").GetInt32()==15 &&
                (string.IsNullOrWhiteSpace(configured) ? Field(c,"name")=="after-action-reports" : Field(c,"id")==configured))
                .Select(c => Field(c,"id")).SingleOrDefault()
                ?? throw new InvalidOperationException("Cannot identify the AAR forum. Check Discord:AarChannelId and bot permissions.");

            await using var prior = new NpgsqlCommand("""
                SELECT aar_thread FROM gc.mission_launch_requests WHERE aar_channel=$1 AND aar_day=$2
                AND aar_thread IS NOT NULL ORDER BY requested_at DESC LIMIT 1
                """, connection, tx);
            prior.Parameters.AddWithValue(channel);
            prior.Parameters.AddWithValue(day);
            thread = await prior.ExecuteScalarAsync(ct) as string;
            if (thread != null)
            {
                try { await Send(client, $"channels/{thread}", null, ct); }
                catch (HttpRequestException e) when (e.StatusCode==HttpStatusCode.NotFound) { thread=null; }
            }
            if (thread == null)
            {
                var active = await Send(client, $"guilds/{guild}/threads/active", null, ct);
                thread = active.GetProperty("threads").EnumerateArray()
                    .Where(t => Field(t,"parent_id")==channel && Field(t,"name")==title)
                    .Select(t => Field(t,"id")).FirstOrDefault();
                thread ??= Field(await Send(client, $"channels/{channel}/threads", new {
                    name=title, message=new { content="AAR Thread" }
                }, ct), "id") ?? throw new InvalidDataException("Discord did not return a thread ID.");
            }
            message = Field(await Send(client, $"channels/{thread}/messages", new {
                embeds=new[] { new { description, color=0xf59e0b } },
                components=DiscordReviews.Buttons(mission),
                allowed_mentions=new { parse=Array.Empty<string>() },
                nonce=Convert.ToBase64String(request.ToByteArray()), enforce_nonce=true
            }, ct), "id") ?? throw new InvalidDataException("Discord did not return a message ID.");
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error,"Discord AAR post for launch {Request} failed on attempt {Attempt}",request,attempts);
            status=attempts>=3 ? "failed" : "pending";
        }
        await using var update = new NpgsqlCommand("""
            UPDATE gc.mission_launch_requests SET aar_status=$2,aar_channel=$3,aar_thread=$4,aar_message=$5,
                aar_attempts=$6,aar_next_attempt=now()+interval '30 seconds',aar_guild=$7 WHERE request_id=$1
            """,connection,tx);
        update.Parameters.AddWithValue(request);
        update.Parameters.AddWithValue(status);
        foreach (var value in new[]{channel,thread,message})
            update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Text, Value=(object?)value??DBNull.Value });
        update.Parameters.AddWithValue(attempts);
        update.Parameters.AddWithValue(config["Discord:GuildId"]??"");
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static string? Field(JsonElement item,string key) => item.GetProperty(key).GetString();

    private static async Task<JsonElement> Send(HttpClient client,string path,object? body,CancellationToken ct)
    {
        using var response = body==null ? await client.GetAsync(path,ct) : await client.PostAsJsonAsync(path,body,ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }
}
