using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class MissionProjection
{
    private static readonly string[] CounterNames=["playSeconds","walkMetres","driveMetres","pilotMetres",
        "radioSecondsClientReported","shots","grenades","bandagesOthers","kills","deaths","commanderMissions",
        "leaderMissions","teamKills","aiKills","deathsByPlayers","deathsByAI"];

    public static async Task<bool> ProjectNext(NpgsqlDataSource database,string archive,CancellationToken token)
    {
        await using var work=await ProjectionWork.Next(database,["stats","session","history"],token);
        if(work is null)return false;
        var bytes=await work.Read(archive,token);if(bytes is null)return true;
        LobbyBatch batch;
        try{batch=LobbyBatch.Read(bytes);}
        catch(Exception error)when(LobbyBatch.IsInvalid(error)){await work.Finish("rejected","invalid_batch",token);return true;}
        using(batch)
        {
            if(batch.Stream!=work.Stream||batch.Id!=work.Recording||batch.Revision!=work.Revision||
                (batch.Stream=="history"&&batch.Root.GetProperty("serverId").GetGuid()!=work.Server))
            {await work.Finish("rejected","envelope_mismatch",token);return true;}
            if(await SessionDeletion.LockAndCheck(work.Connection,work.Transaction,work.Server,batch.Id,token))
            {await work.Finish("rejected","session_deleted",token);return true;}
            await work.Transaction.SaveAsync("projection",token);
            try
            {
                await Project(work,batch,token);
                await work.Finish("projected",null,token);
            }
            catch(InvalidDataException)
            {
                await work.Transaction.RollbackAsync("projection",token);
                await work.Finish("rejected","continuity_conflict",token);
            }
        }
        return true;
    }

    private static async Task Project(ProjectionWork work,LobbyBatch batch,CancellationToken token)
    {
        var root=batch.Root;
        var world=root.GetProperty("world").GetString()!;
        var started=root.GetProperty("startedAt").GetInt64();
        var finished=root.GetProperty(batch.Stream=="stats"?"final":"closed").GetBoolean();
        var complete=batch.Stream!="session"&&root.GetProperty("complete").GetBoolean();
        var drops=batch.Stream=="session"?root.GetProperty("droppedRecords").GetInt32():0;
        await using(var peers=Command(work,"""
            SELECT revision,world,started_at,finished FROM gc.mission_batches
            WHERE server_id=$1 AND mission_id=$2 AND stream=$3
            """,work.Server,batch.Id,batch.Stream))
        {
            await using var reader=await peers.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                var revision=reader.GetInt32(0);
                if(reader.GetString(1)!=world||reader.GetInt64(2)!=started||
                    (revision<batch.Revision&&reader.GetBoolean(3))||(revision>batch.Revision&&finished))
                    throw new InvalidDataException("Mission metadata or closure conflict.");
            }
        }
        int? first=null,last=null;double? from=null,until=null;
        if(batch.Stream=="session")
        {
            foreach(var entry in root.GetProperty("events").EnumerateArray())
            {
                var sequence=entry.GetProperty("sequence").GetInt32();
                var seconds=entry.GetProperty("sessionSeconds").GetDouble();
                first??=sequence;from??=seconds;last=sequence;until=seconds;
                await using(var existing=Command(work,"SELECT detail FROM gc.session_events WHERE server_id=$1 AND mission_id=$2 AND sequence=$3",work.Server,batch.Id,sequence))
                {
                    if(await existing.ExecuteScalarAsync(token) is string detail)
                    {
                        using var previous=JsonDocument.Parse(detail);
                        if(!JsonElement.DeepEquals(previous.RootElement,entry))throw new InvalidDataException("Conflicting event.");
                        continue;
                    }
                }
                await using var insert=Command(work,"""
                    INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                    """,work.Server,batch.Id,sequence,seconds,entry.GetProperty("type").GetString()!,
                    entry.GetProperty("actor").GetString()!,entry.GetProperty("target").GetString()!,entry.GetRawText());
                await insert.ExecuteNonQueryAsync(token);
                if (entry.GetProperty("type").GetString()=="admin")
                {
                    string Field(string key) => entry.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString()! : "";
                    var detail=Field("detail");
                    var firstBar=detail.IndexOf(" | ",StringComparison.Ordinal);
                    var lastBar=detail.LastIndexOf(" | ",StringComparison.Ordinal);
                    var action=firstBar<0 ? "Admin action" : detail[..firstBar];
                    var context=lastBar>firstBar ? detail[(firstBar+3)..lastBar] : "";
                    var outcome=lastBar<0 ? detail : detail[(lastBar+3)..];
                    var actor=new[]{Field("actorName"),Field("actor"),"Server"}.First(x=>x.Length>0);
                    var target=new[]{Field("targetName"),Field("target"),context,"Session"}.First(x=>x.Length>0);
                    await using var post=Command(work,"""
                        INSERT INTO gc.admin_action_posts(source_key,occurred_at,origin,actor,action,target,outcome,feed_visible,display_summary,warning_due,warning_queued_at)
                        VALUES($1,to_timestamp($2+$3),'Game',$4,$5,
                            coalesce(nullif(gc.named_admin_event($10,$11,$8::jsonb)->>'targetName',''),$6),
                            $7,gc.visible_admin_event($8::jsonb),nullif($9,''),
                            CASE WHEN $12 THEN now() END, CASE WHEN $12 THEN now() END)
                        ON CONFLICT DO NOTHING
                        """,$"game/{work.Server}/{batch.Id}/{sequence}",started,seconds,actor,action,target,outcome,entry.GetRawText(),Field("adminSummary"),work.Server,batch.Id,
                        work.FromGameServer && ((action=="player-warn" && outcome=="Warning dispatched.") ||
                            (action=="player-kick" && outcome=="dispatched-player-kick") ||
                            (action=="player-ban" && outcome.StartsWith("applied apiCode=",StringComparison.Ordinal))));
                    await post.ExecuteNonQueryAsync(token);
                }
            }
            // Sequence order must also be chronological across independently arriving batches.
            await using var order=Command(work,"""
                SELECT EXISTS(SELECT 1 FROM (
                    SELECT session_seconds,lag(session_seconds) OVER(ORDER BY sequence) AS previous
                    FROM gc.session_events WHERE server_id=$1 AND mission_id=$2) e WHERE session_seconds<previous)
                """,work.Server,batch.Id);
            if(await order.ExecuteScalarAsync(token) is true)throw new InvalidDataException("Session time moved backwards.");
        }
        if(batch.Stream=="stats")
        {
            await using var latest=Command(work,"SELECT max(revision) FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND stream='stats'",work.Server,batch.Id);
            var latestRevision=await latest.ExecuteScalarAsync(token);
            if(latestRevision is not int previous||batch.Revision>previous)
            {
                await using(var remove=Command(work,"DELETE FROM gc.mission_players WHERE server_id=$1 AND mission_id=$2",work.Server,batch.Id))await remove.ExecuteNonQueryAsync(token);
                // Bound transient buffers and round trips without committing a partial roster.
                // Every batch belongs to the same receipt transaction and savepoint.
                await using var writes=new NpgsqlBatch(work.Connection,work.Transaction);
                var counters=new Dictionary<string,JsonElement>(CounterNames.Length);
                int pending=0;
                foreach(var player in root.GetProperty("players").EnumerateArray())
                {
                    if (player.TryGetProperty("steamId", out var steam))
                    {
                        if (steam.ValueKind != JsonValueKind.String) throw new InvalidDataException("Invalid Steam ID.");
                        if (!string.IsNullOrEmpty(steam.GetString()))
                            writes.BatchCommands.Add(SteamAccounts.Observation(work.Server,batch.Id,
                                player.GetProperty("identity").GetString()!,steam.GetString()!,work.FromGameServer));
                    }
                    // Only the dedicated server can supply a platform attribution.
                    string? platform=null;
                    if(work.FromGameServer)
                    {
                        if(player.TryGetProperty("platform",out var kind) && kind.ValueKind==JsonValueKind.String
                            && kind.GetString() is "steam" or "xbox" or "psn") platform=kind.GetString();
                        if (steam.ValueKind==JsonValueKind.String && SteamAccounts.ValidId(steam.GetString()))
                            platform="steam";
                    }
                    // Optional counters remain absent, not invented zeroes.
                    counters.Clear();
                    foreach(var key in CounterNames)
                        if(player.TryGetProperty(key,out var value)) counters.Add(key,value);
                    var details=MissionDetails.Snapshot(player);
                    var insert=new NpgsqlBatchCommand("""
                        INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details,platform,longest_kill_metres)
                        VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9)
                        """);
                    insert.Parameters.AddWithValue(work.Server);
                    insert.Parameters.AddWithValue(batch.Id);
                    insert.Parameters.AddWithValue(batch.Revision);
                    insert.Parameters.AddWithValue(player.GetProperty("identity").GetString()!);
                    insert.Parameters.AddWithValue(player.GetProperty("name").GetString()!);
                    insert.Parameters.AddWithValue(JsonSerializer.Serialize(counters));
                    insert.Parameters.AddWithValue(details);
                    insert.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)platform??DBNull.Value);
                    insert.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)PlayerService.KillRange(player).Metres??DBNull.Value);
                    writes.BatchCommands.Add(insert);
                    pending+=details.Length;
                    if (writes.BatchCommands.Count>=128 || pending>=512*1024)
                    {
                        await writes.ExecuteNonQueryAsync(token);
                        writes.BatchCommands.Clear();
                        pending=0;
                    }
                }
                if (writes.BatchCommands.Count>0) await writes.ExecuteNonQueryAsync(token);
            }
        }
        var header=JsonSerializer.Serialize(root.EnumerateObject().Where(p=>p.Name is not("players" or "events" or "deaths"))
            .ToDictionary(p=>p.Name,p=>p.Value));
        await using var metadata=Command(work,"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records,
                first_sequence,last_sequence,first_seconds,last_seconds)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14)
            RETURNING CASE WHEN stream='stats' THEN finished ELSE EXISTS (
                SELECT FROM gc.mission_batches b WHERE b.server_id=$1 AND b.mission_id=$2 AND b.stream='stats' AND b.finished
            ) END
            """,work.Server,batch.Id,batch.Stream,batch.Revision,header,world,started,finished,complete,drops);
        metadata.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)first??DBNull.Value);
        metadata.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)last??DBNull.Value);
        metadata.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)from??DBNull.Value);
        metadata.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)until??DBNull.Value);
        // The final stats snapshot, POSTGAME history and last combat events can
        // arrive in any order. No extra round trip until stats are final.
        if (await metadata.ExecuteScalarAsync(token) is true)
        {
            await using var queue=Command(work,"""
                INSERT INTO gc.combat_backfill(server_id,mission_id,started_at,revision)
                SELECT * FROM gc.closed_combat_sources WHERE server_id=$1 AND mission_id=$2
                ON CONFLICT DO NOTHING
                """,work.Server,batch.Id);
            await queue.ExecuteNonQueryAsync(token);
        }
    }

    private static NpgsqlCommand Command(ProjectionWork work,string sql,params object[] values)
    {
        var command=new NpgsqlCommand(sql,work.Connection,work.Transaction);
        foreach(var value in values)command.Parameters.AddWithValue(value);
        return command;
    }
}
