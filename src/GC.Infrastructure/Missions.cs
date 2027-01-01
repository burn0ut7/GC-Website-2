using System.Text;
using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class Missions
{
    public static async Task<object> List(NpgsqlDataSource database,Guid server,Guid? after,CancellationToken token,bool reported=false)
    {
        await using var query=database.CreateCommand(reported ? """
            SELECT mission_id FROM gc.reported_missions WHERE server_id=$1 AND ($2::uuid IS NULL OR mission_id>$2)
            ORDER BY mission_id LIMIT 51
            """ : """
            SELECT mission_id FROM (
                SELECT mission_id FROM gc.mission_batches WHERE server_id=$1
                UNION SELECT mission_id FROM gc.telemetry_batches WHERE server_id=$1
            ) m WHERE ($2::uuid IS NULL OR mission_id>$2) ORDER BY mission_id LIMIT 51
            """);
        query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,(object?)after??DBNull.Value);
        var ids=new List<Guid>();await using var reader=await query.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))ids.Add(reader.GetGuid(0));
        return new { serverId=server,missionIds=ids.Take(50),nextAfter=ids.Count>50?(Guid?)ids[49]:null };
    }

    public static async Task<object?> Summary(NpgsqlDataSource database,Guid server,Guid mission,CancellationToken token,
        bool report=false,bool includeAdmin=true)
    {
        // One repeatable snapshot so latest headers, counts and completeness describe the same revision set.
        await using var connection=await database.OpenConnectionAsync(token);
        await using var transaction=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,token);
        await using var deleted=new NpgsqlCommand("SELECT 1 FROM gc.deleted_sessions WHERE server_id=$1 AND mission_id=$2",connection,transaction);
        deleted.Parameters.AddWithValue(server);deleted.Parameters.AddWithValue(mission);
        if(await deleted.ExecuteScalarAsync(token) is not null)return null;
        var streams=new Dictionary<string,object>();
        foreach(var stream in new[]{"stats","session","history"})
        {
            await using var query=new NpgsqlCommand("""
                SELECT revision,header,finished,source_complete,dropped_records,
                    (SELECT count(*) FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND stream=$3)
                FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND stream=$3 ORDER BY revision DESC LIMIT 1
                """,connection,transaction);
            query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);query.Parameters.AddWithValue(stream);
            await using var reader=await query.ExecuteReaderAsync(token);
            if(!await reader.ReadAsync(token)){streams[stream]=new{available=false};continue;}
            using var doc=JsonDocument.Parse(reader.GetString(1));
            var header=doc.RootElement;
            var allowed=stream switch
            {
                "history"=>new[]{"world","startedAt","endedAt","serverName","missionName","author","hostKind","scenarioPath","scenarioResource","description","commanders","observedSeconds","status","outcome","outcomeLabel","factionResults","resultFactions","winningFactions","sessionPerformance","gamePerformance","phases","factions"},
                "stats"=>new[]{"schemaVersion","world","startedAt","durationSeconds","playtimeBasis","minimumPlayersForPlaytime"},
                _=>new[]{"world","startedAt"}
            };
            var metadata=header.EnumerateObject().Where(p=>allowed.Contains(p.Name,StringComparer.Ordinal)).ToDictionary(p=>p.Name,p=>p.Value.Clone());
            var contiguous=reader.GetInt64(5)==(long)reader.GetInt32(0)+1;
            streams[stream]=new{available=true,latestRevision=reader.GetInt32(0),batches=reader.GetInt64(5),closed=reader.GetBoolean(2),
                sourceComplete=stream=="session"?(bool?)null:reader.GetBoolean(3),allBatchesPresent=contiguous,droppedRecords=reader.GetInt32(4),metadata};
        }
        var recordings=new List<Guid>();
        await using(var query=new NpgsqlCommand("SELECT DISTINCT recording_id FROM gc.telemetry_batches WHERE server_id=$1 AND mission_id=$2 ORDER BY recording_id LIMIT 51",connection,transaction))
        {
            query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);
            await using var reader=await query.ExecuteReaderAsync(token);while(await reader.ReadAsync(token))recordings.Add(reader.GetGuid(0));
        }
        var statuses=new List<object>();
        await using(var query=new NpgsqlCommand("""
            SELECT stream,status,count(*) FROM gc.ingest_receipts r WHERE server_id=$1 AND
                ((stream<>'telemetry' AND recording_id=$2) OR (stream='telemetry' AND recording_id IN
                    (SELECT recording_id FROM gc.telemetry_batches WHERE server_id=$1 AND mission_id=$2))) GROUP BY stream,status
            """,connection,transaction))
        {
            query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);
            await using var reader=await query.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))statuses.Add(new{stream=reader.GetString(0),status=reader.GetString(1),batches=reader.GetInt64(2)});
        }
        if(statuses.Count==0)return null;
        var types=new Dictionary<string,long>();
        // Count the clock bins and sequence coverage in one pass. The small
        // joined subset has its own indexed lookup, independent of shot volume.
        var activity=new List<object>();
        long events=0,recordedJoiners=0;
        int first=int.MaxValue,last=0;
        await using(var query=new NpgsqlCommand("""
            SELECT event_type,count(*),CASE WHEN $3 AND event_type IN ('shot','kill','aiKill','teamKill','death','damage')
                AND session_seconds>=0 AND session_seconds<604800 THEN floor(session_seconds/60)::int END AS minute,
                min(sequence),max(sequence),
                (SELECT count(DISTINCT actor) FROM gc.session_events WHERE server_id=$1 AND mission_id=$2
                    AND event_type='joined' AND actor<>'')
            FROM gc.session_events WHERE server_id=$1 AND mission_id=$2
            GROUP BY event_type,minute
            """,connection,transaction))
        {
            query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);
            query.Parameters.AddWithValue(report);
            await using var reader=await query.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                var type=reader.GetString(0);var count=reader.GetInt64(1);
                events+=count;
                first=Math.Min(first,reader.GetInt32(3));
                last=Math.Max(last,reader.GetInt32(4));
                recordedJoiners=reader.GetInt64(5);
                if(!includeAdmin && type=="admin")continue;
                types[type]=types.GetValueOrDefault(type)+count;
                if(!reader.IsDBNull(2))activity.Add(new {type,count,minute=reader.GetInt32(2)});
            }
        }
        return new {serverId=server,missionId=mission,streams,receipts=statuses,eventTypes=types,eventCount=types.Values.Sum(),activity,
            eventSequenceContiguous=events==0?(bool?)null:first==1&&events==last,
            recordedJoiners,recordingIds=recordings.Take(50),moreRecordings=recordings.Count>50,
            completeness="Missing streams are unknown, not zero. Check closure, sourceComplete, revision/sequence coverage, drops and rejected/pending receipts together. Telemetry has its own recording completeness. Statistics and session clocks have different origins."};
    }

    public static async Task<object> Players(NpgsqlDataSource database,Guid server,Guid mission,string? after,CancellationToken token)
    {
        if(after?.Length>256)throw new ArgumentException("Invalid player cursor.");
        await using var query=database.CreateCommand("""
            SELECT identity,name,revision,counters,details FROM gc.mission_players WHERE server_id=$1 AND mission_id=$2
            AND ($3::text IS NULL OR identity COLLATE "C">$3 COLLATE "C") ORDER BY identity COLLATE "C" LIMIT 51
            """);
        query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);
        query.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)after??DBNull.Value);
        var players=new List<object>();string? cursor=null;bool more=false;
        await using var reader=await query.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))
        {
            if(players.Count==50){more=true;break;}
            using var doc=JsonDocument.Parse(reader.GetString(3));cursor=reader.GetString(0);
            players.Add(new{identity=cursor,name=reader.GetString(1),revision=reader.GetInt32(2),counters=doc.RootElement.Clone(),details=MissionDetails.Report(reader.IsDBNull(4)?null:reader.GetString(4))});
        }
        return new{players,nextAfter=more?cursor:null,semantics="Latest cumulative statistics snapshot, not a sum of revisions. Missing optional counters remain absent. Restart pagination if the mission stats revision changes."};
    }

    public static async Task<JsonElement?> HitLocations(NpgsqlDataSource database,Guid server,Guid mission,CancellationToken token)
    {
        await using var query=database.CreateCommand("""
            SELECT hit_locations FROM gc.mission_batches
            WHERE server_id=$1 AND mission_id=$2 AND stream='stats'
              AND NOT EXISTS(SELECT FROM gc.deleted_sessions WHERE server_id=$1 AND mission_id=$2)
            ORDER BY revision DESC LIMIT 1
            """);
        query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);
        return await query.ExecuteScalarAsync(token) is string json?JsonSerializer.Deserialize<JsonElement>(json):null;
    }

    public static async Task<object> Events(NpgsqlDataSource database,Guid server,Guid mission,int after,string? type,CancellationToken token,bool significantAdminOnly=false,bool includeAdmin=true,
        string? search=null,string? identity=null,double? fromSeconds=null,double? beforeSeconds=null)
    {
        if(after<0||type?.Length>32||identity?.Length>256||search?.Length>160||fromSeconds<0||beforeSeconds<0||
            fromSeconds>=beforeSeconds || (fromSeconds.HasValue && !double.IsFinite(fromSeconds.Value)) ||
            (beforeSeconds.HasValue && !double.IsFinite(beforeSeconds.Value)))throw new ArgumentException("Invalid event query.");
        await using var query=database.CreateCommand("""
            SELECT sequence,CASE WHEN event_type='admin' THEN gc.named_admin_event(server_id,mission_id,detail::jsonb)::text ELSE detail END FROM gc.session_events WHERE server_id=$1 AND mission_id=$2 AND sequence>$3
                AND ($6 OR event_type<>'admin')
                AND ($4::text IS NULL OR event_type=$4)
                AND CASE WHEN $5 AND event_type='admin' THEN gc.visible_admin_event(detail::jsonb) ELSE true END
                AND ($7::text IS NULL OR actor=$7 OR target=$7)
                AND ($8::float8 IS NULL OR session_seconds>=$8) AND ($9::float8 IS NULL OR session_seconds<$9)
                AND (cardinality($10::text[])=0 OR NOT EXISTS (
                    SELECT FROM unnest($10::text[]) term WHERE strpos(lower(
                        CASE WHEN event_type='admin' AND $6 THEN gc.named_admin_event(server_id,mission_id,detail::jsonb)::text
                        ELSE detail END),lower(term))=0))
                ORDER BY sequence LIMIT 101
            """);
        query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(mission);query.Parameters.AddWithValue(after);
        query.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)type??DBNull.Value);
        query.Parameters.AddWithValue(significantAdminOnly);query.Parameters.AddWithValue(includeAdmin);
        query.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)identity??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Double,(object?)fromSeconds??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Double,(object?)beforeSeconds??DBNull.Value);
        query.Parameters.AddWithValue((search??"").Split((char[]?)null,12,StringSplitOptions.RemoveEmptyEntries));
        var events=new List<JsonElement>();var size=0;var cursor=after;var more=false;
        await using var reader=await query.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))
        {
            var text=reader.GetString(1);var bytes=Encoding.UTF8.GetByteCount(text);
            if(bytes>2*1024*1024)throw new InvalidDataException("Event exceeds read limit; inspect its private source archive.");
            if(events.Count==100||size+bytes>2*1024*1024){more=true;break;}
            using var doc=JsonDocument.Parse(text);events.Add(doc.RootElement.Clone());size+=bytes;cursor=reader.GetInt32(0);
        }
        return new{events,nextAfterSequence=more?(int?)cursor:null,semantics="Recorded session events; pagination is stable only once projection is complete."};
    }
}
