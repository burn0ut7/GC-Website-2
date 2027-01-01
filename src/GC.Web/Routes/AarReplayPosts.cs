using System.Net.Http.Headers;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal sealed class AarReplayPosts(NpgsqlDataSource db,IHttpClientFactory clients,IConfiguration config,
    ILogger<AarReplayPosts> log) : BackgroundService
{
    private volatile string state="starting";
    internal string State => state;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config["Discord:BotToken"])) { state="missing bot configuration"; return; }
        while (!ct.IsCancellationRequested)
        {
            try { await RunNext(ct); state="waiting"; }
            catch(Exception e) when (!ct.IsCancellationRequested) { state=e is PostgresException pg ? $"database {pg.SqlState}: {pg.MessageText}" : e.GetType().Name; log.LogWarning(e,"AAR replay delivery failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30),ct);
        }
    }

    private async Task RunNext(CancellationToken ct)
    {
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var gate=new NpgsqlCommand("SELECT pg_try_advisory_lock(741552904)",connection);
        if (await gate.ExecuteScalarAsync(ct) is not true) return;
        try { await Deliver(connection,ct); }
        finally
        {
            await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(741552904)",connection);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private async Task Deliver(NpgsqlConnection connection,CancellationToken ct)
    {
        // Bind a single matching playthrough in the acknowledged startup window. The local launch queue
        // uses a synthetic server ID; the delivery worker supplies the real profile's server ID.
        await using var discover=new NpgsqlCommand("""
            WITH matches AS (
                SELECT r.request_id,h.mission_id,h.server_id,count(*) OVER(PARTITION BY r.request_id) candidates,
                       count(*) OVER(PARTITION BY h.server_id,h.mission_id) launches
                FROM gc.mission_launch_requests r JOIN gc.mission_batches h
                ON h.server_id=coalesce(r.aar_capture_server,r.server_id) AND h.stream='history' AND h.revision=0
                AND h.started_at BETWEEN floor(extract(epoch FROM r.claimed_at)) AND ceil(extract(epoch FROM r.finished_at))+60
                LEFT JOIN LATERAL (
                    SELECT nullif(h2.header::jsonb->>'scenarioResource','') resource,
                           nullif(h2.header::jsonb->>'scenarioPath','') path
                    FROM gc.mission_batches h2 WHERE h2.server_id=h.server_id AND h2.mission_id=h.mission_id AND h2.stream='history'
                    AND (nullif(h2.header::jsonb->>'scenarioResource','') IS NOT NULL OR nullif(h2.header::jsonb->>'scenarioPath','') IS NOT NULL)
                    ORDER BY h2.revision DESC LIMIT 1
                ) scenario ON true
                WHERE r.aar_status='posted' AND r.aar_replay_enabled AND r.aar_session IS NULL
                AND (lower(scenario.resource)=lower(r.manifest->>'scenario')
                    OR (scenario.resource ~ '^[0-9A-Fa-f]{16}$'
                        AND lower(scenario.resource)=lower(substring(r.manifest->>'scenario' from '^\{([0-9A-Fa-f]{16})\}')))
                    OR (scenario.resource IS NULL AND lower(replace(scenario.path,chr(92),'/'))=lower(substr(r.manifest->>'scenario',19))))
                AND NOT EXISTS(SELECT 1 FROM gc.mission_launch_requests n WHERE n.server_id=r.server_id
                    AND n.claimed_at>r.claimed_at AND n.claimed_at<=to_timestamp(h.started_at))
                AND NOT EXISTS(SELECT 1 FROM gc.mission_launch_requests used WHERE used.aar_capture_server=h.server_id AND used.aar_session=h.mission_id)
            ) UPDATE gc.mission_launch_requests r SET aar_session=m.mission_id,aar_capture_server=m.server_id
            FROM matches m WHERE r.request_id=m.request_id AND m.candidates=1 AND m.launches=1;
            INSERT INTO gc.aar_replay_posts(request_id,recording_id)
            SELECT r.request_id,t.recording_id FROM gc.mission_launch_requests r JOIN gc.telemetry_batches t
                ON t.server_id=r.aar_capture_server AND t.mission_id=r.aar_session
            WHERE r.aar_status='posted' AND EXISTS(SELECT FROM gc.reported_missions m WHERE m.server_id=t.server_id AND m.mission_id=t.mission_id)
            AND EXISTS(SELECT 1 FROM gc.mission_batches h WHERE h.server_id=t.server_id
                AND h.mission_id=t.mission_id AND h.stream='history' AND h.header::jsonb->>'status'='completed')
            AND NOT EXISTS(SELECT 1 FROM gc.aar_replay_posts p WHERE p.request_id=r.request_id AND p.recording_id=t.recording_id)
            GROUP BY r.request_id,t.server_id,t.recording_id HAVING bool_or(t.closed) AND sum(t.record_count)>0
                AND (min(t.revision)=0 AND count(*)=max(t.revision)+1 OR NOT EXISTS (
                    SELECT 1 FROM gc.ingest_receipts i WHERE i.server_id=t.server_id AND i.recording_id=t.recording_id
                    AND i.stream='telemetry' AND (i.status='received_unvalidated' OR i.processed_at>now()-interval '5 minutes'))) ON CONFLICT DO NOTHING
            """,connection);
        state="matching launches";
        await discover.ExecuteNonQueryAsync(ct);
        await using var query=new NpgsqlCommand("""
            SELECT r.request_id,r.aar_capture_server,r.aar_session,p.recording_id,r.aar_thread,p.nonce,m.name,p.first_upload_at
            FROM gc.aar_replay_posts p JOIN gc.mission_launch_requests r USING(request_id)
            JOIN gc.catalog_missions m ON m.id=r.catalog_id
            WHERE p.message_id IS NULL AND p.next_attempt<=now() AND r.aar_status='posted'
            AND EXISTS(SELECT 1 FROM gc.reported_missions d WHERE d.server_id=r.aar_capture_server AND d.mission_id=r.aar_session)
            ORDER BY p.next_attempt LIMIT 1
            """,connection);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return;
        var request=row.GetGuid(0);var server=row.GetGuid(1);var session=row.GetGuid(2);var recording=row.GetGuid(3);
        var thread=row.GetString(4);var nonce=row.GetGuid(5);var title=row.GetString(6);
        DateTime? firstUpload=row.IsDBNull(7)?null:row.GetDateTime(7);
        await row.CloseAsync();
        await using var begin=new NpgsqlCommand("""
            UPDATE gc.aar_replay_posts SET attempts=attempts+1,next_attempt=now()+interval '1 minute'*least(60,1<<least(attempts,6))
            WHERE request_id=$1 AND recording_id=$2
            """,connection);
        begin.Parameters.AddWithValue(request);begin.Parameters.AddWithValue(recording);
        await begin.ExecuteNonQueryAsync(ct);

        using var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        client.Timeout=TimeSpan.FromMinutes(2);
        var filename=$"replay-{recording:N}-8x.mp4";
        var message=firstUpload.HasValue?await FindUpload(client,thread,recording,firstUpload.Value,ct):null;
        if(message==null)
        {
            byte[] video;
            state="rendering "+recording;
            try { video=await AarReplayRenderer.Render(db,config,server,recording,ct); }
            catch(Exception e) when (!ct.IsCancellationRequested)
            {
                await using var failure=new NpgsqlCommand("UPDATE gc.aar_replay_posts SET last_error=$3 WHERE request_id=$1 AND recording_id=$2",connection);
                failure.Parameters.AddWithValue(request);failure.Parameters.AddWithValue(recording);
                var reason=e.Message switch {
                    "Replay encoder: Map terrain is unavailable. Reload playback and try again." => "map_unavailable",
                    "Replay encoder: Map terrain is still loading. Try exporting again." => "map_timeout",
                    "Replay encoder: This recording exceeds the video size limit at this speed." => "video_size",
                    "Replay encoder: Incomplete replay data." => "record_count",
                    _ => e.GetType().Name
                };
                failure.Parameters.AddWithValue(reason);
                await failure.ExecuteNonQueryAsync(ct);
                throw;
            }
            await using var sending=new NpgsqlCommand("""
                UPDATE gc.aar_replay_posts SET first_upload_at=coalesce(first_upload_at,now())
                WHERE request_id=$1 AND recording_id=$2 AND EXISTS
                    (SELECT 1 FROM gc.reported_missions WHERE server_id=$3 AND mission_id=$4)
                """,connection);
            sending.Parameters.AddWithValue(request);sending.Parameters.AddWithValue(recording);
            sending.Parameters.AddWithValue(server);sending.Parameters.AddWithValue(session);
            if(await sending.ExecuteNonQueryAsync(ct)!=1)return;
            using var body=new MultipartFormDataContent();
            body.Add(new StringContent(JsonSerializer.Serialize(new {
                content=$"**{title}** · 8× replay\n[View mission report](https://new.globalconflicts.net/sessions/{server}/{session}) · [Interactive replay](https://new.globalconflicts.net/playback?server={server}&recording={recording})",
                nonce=Convert.ToBase64String(nonce.ToByteArray()),enforce_nonce=true,allowed_mentions=new {parse=Array.Empty<string>()},
                attachments=new[]{new {id=0,filename}}
            }),System.Text.Encoding.UTF8,"application/json"),"payload_json");
            using var file=new ByteArrayContent(video);
            file.Headers.ContentType=new MediaTypeHeaderValue("video/mp4");
            body.Add(file,"files[0]",filename);
            using var response=await client.PostAsync($"channels/{thread}/messages",body,ct);
            response.EnsureSuccessStatusCode();
            message=(await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()
                ?? throw new InvalidDataException("Missing Discord message receipt");
        }
        await using var ack=new NpgsqlCommand("UPDATE gc.aar_replay_posts SET message_id=$3,last_error=NULL WHERE request_id=$1 AND recording_id=$2",connection);
        ack.Parameters.AddWithValue(request);ack.Parameters.AddWithValue(recording);ack.Parameters.AddWithValue(message);
        await ack.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string?> FindUpload(HttpClient client,string thread,Guid recording,DateTime since,CancellationToken ct)
    {
        var me=await client.GetFromJsonAsync<JsonElement>("users/@me",ct);
        var author=me.GetProperty("id").GetString();
        string before="";
        do
        {
            var page=await client.GetFromJsonAsync<JsonElement>($"channels/{thread}/messages?limit=100{before}",ct);
            foreach(var item in page.EnumerateArray())
            {
                if(item.GetProperty("author").GetProperty("id").GetString()==author &&
                   item.GetProperty("attachments").EnumerateArray().Any(a=>a.GetProperty("filename").GetString() is string name && (name==$"replay-{recording:N}-8x.mp4" || name==$"replay-{recording:N}-10x.mp4")))
                    return item.GetProperty("id").GetString();
            }
            if(page.GetArrayLength()<100 || page[99].GetProperty("timestamp").GetDateTimeOffset()<since.AddMinutes(-1))return null;
            before="&before="+page[99].GetProperty("id").GetString();
        } while(!ct.IsCancellationRequested);
        ct.ThrowIfCancellationRequested();
        return null;
    }
}
