using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

internal static class AdminPerformance
{
    internal sealed record Interval(double From,double At,double? Fps,int Samples,int? Low,bool Gap,
        double? NewMin,double? LongestGap);
    internal sealed record Frame(double At,float Fps,float AvgMs,float MinMs,float MaxMs,long? Memory,
        int? Players,int? Ai,int? Vehicles,int Warnings,int Errors);
    internal sealed record Resource(double At,float? Cpu,long Bytes,int? Players,long ProcessStart,float? ReceiveMbps,float? SendMbps);
    internal sealed record Phase(string Name,double At);
    internal sealed record Report(JsonElement Session,List<Interval> History,List<Frame> Frames,List<Resource> Resources,List<Phase> Phases,
        bool Truncated,double? EventOffset,int? Dropped,bool? Closed,int[] MissingRevisions);

    private static double? Number(JsonElement data,string name) =>
        data.ValueKind==JsonValueKind.Object && data.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.Number
            && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
    private static int? Count(JsonElement data,string name) =>
        Number(data,name) is double n && n>=0 && n<=int.MaxValue && n==Math.Truncate(n) ? (int)n : null;

    // History contains cumulative samples, not one FPS per revision. Difference
    // weighted totals between revisions and leave resets or absent intervals unknown.
    internal static List<Interval> Intervals(IEnumerable<(int Revision,JsonElement Header)> rows)
    {
        var result=new List<Interval>();
        int previous=0,lastRevision=-1;
        int? low=0;
        double sum=0,from=0;
        double? min=null,gap=null;
        foreach(var (revision,header) in rows)
        {
            if(Number(header,"observedSeconds") is not double at || at<0 ||
                !header.TryGetProperty("sessionPerformance",out var perf) ||
                Count(perf,"samples") is not int n || n==0 || Number(perf,"meanSampleFps") is not double mean || mean<0) continue;
            var total=mean*n;
            if(!double.IsFinite(total)) continue;
            var below=Count(perf,"samplesBelow15Fps");
            var minimum=Number(perf,"minimumSampleFps");
            var longest=Number(perf,"largestSampleGapSeconds");
            var reset=n<previous || at<from || total<sum-0.05 || below<low;
            var delta=n-previous;
            if(reset || delta>0)
            {
                var valid=!reset && delta>0;
                var estimated=valid?Math.Max(0,(total-sum)/delta):(double?)null;
                int? added=valid && below-low<=delta ? below-low : null;
                result.Add(new(Math.Min(at,from),at,estimated,valid?delta:0,added,
                    reset || revision!=lastRevision+1,
                    valid && (min is null || minimum<min) ? minimum : null,
                    valid && (gap is null || longest>gap) ? longest : null));
            }
            previous=n;sum=total;from=at;low=below;min=minimum;gap=longest;lastRevision=revision;
        }
        return result;
    }

    internal static async Task<List<Frame>> Frames(NpgsqlDataSource db,Guid server,long origin,long end,CancellationToken ct)
    {
        await using var query=db.CreateCommand("""
            SELECT extract(epoch FROM measured_at)::float8-$2,fps,average_ms,minimum_ms,maximum_ms,memory_kb,
                players,ai,vehicles,warnings,errors
            FROM gc.server_performance WHERE server_id=$1
                AND measured_at>=to_timestamp($2) AND measured_at<=to_timestamp($3)
            ORDER BY measured_at LIMIT 20001
            """);
        query.Parameters.AddWithValue(server);
        query.Parameters.AddWithValue(origin);
        query.Parameters.AddWithValue(end);
        await using var reader=await query.ExecuteReaderAsync(ct);
        var frames=new List<Frame>();
        while(await reader.ReadAsync(ct))
            frames.Add(new(reader.GetDouble(0),reader.GetFloat(1),reader.GetFloat(2),reader.GetFloat(3),reader.GetFloat(4),
                reader.IsDBNull(5)?null:reader.GetInt64(5),reader.IsDBNull(6)?null:reader.GetInt32(6),
                reader.IsDBNull(7)?null:reader.GetInt32(7),reader.IsDBNull(8)?null:reader.GetInt32(8),
                reader.GetInt32(9),reader.GetInt32(10)));
        return frames;
    }

    internal static async Task<List<Resource>> Resources(NpgsqlDataSource db,Guid server,long origin,long end,CancellationToken ct)
    {
        await using var query=db.CreateCommand("""
            SELECT extract(epoch FROM measured_at)::float8-$2,cpu_percent,working_set_bytes,players,
                floor(extract(epoch FROM process_started_at))::bigint,receive_mbps,send_mbps
            FROM gc.server_resource_samples WHERE server_id=$1
                AND measured_at>=to_timestamp($2) AND measured_at<=to_timestamp($3)
            ORDER BY measured_at LIMIT 20001
            """);
        query.Parameters.AddWithValue(server);
        query.Parameters.AddWithValue(origin);
        query.Parameters.AddWithValue(end);
        await using var reader=await query.ExecuteReaderAsync(ct);
        var rows=new List<Resource>();
        while(await reader.ReadAsync(ct))
            rows.Add(new(reader.GetDouble(0),reader.IsDBNull(1)?null:reader.GetFloat(1),reader.GetInt64(2),
                reader.IsDBNull(3)?null:reader.GetInt32(3),reader.GetInt64(4),
                reader.IsDBNull(5)?null:reader.GetFloat(5),reader.IsDBNull(6)?null:reader.GetFloat(6)));
        return rows;
    }

    internal static async Task<Report?> Read(NpgsqlDataSource db,Guid server,Guid session,CancellationToken ct)
    {
        if(await AdminStatistics.Run(db,server,session,ct) is not {} run) return null;
        var origin=run.GetProperty("start").GetInt64();
        var historyOffset=run.GetProperty("historyOffset").GetInt64();
        var end=run.GetProperty("end").GetInt64();
        await using var query=db.CreateBatch();
        void Add(string sql)
        {
            var command=new NpgsqlBatchCommand(sql);
            command.Parameters.AddWithValue(server);
            command.Parameters.AddWithValue(session);
            query.BatchCommands.Add(command);
        }
        Add("""
            SELECT revision,jsonb_build_object('sessionPerformance',data->'sessionPerformance',
                'observedSeconds',data->'observedSeconds')::text
            FROM (SELECT revision,header::jsonb data FROM gc.mission_batches
                WHERE server_id=$1 AND mission_id=$2 AND stream='history' ORDER BY revision LIMIT 10001) t ORDER BY revision
            """);
        Add("""
            SELECT (header::jsonb->'phases')::text FROM gc.mission_batches
                WHERE server_id=$1 AND mission_id=$2 AND stream='history' ORDER BY revision DESC LIMIT 1
            """);
        Add("""
            SELECT started_at,dropped_records,finished FROM gc.mission_batches
                WHERE server_id=$1 AND mission_id=$2 AND stream='session' ORDER BY revision DESC LIMIT 1
            """);
        var snapshots=new List<(int,JsonElement)>();
        var missing=new List<int>();
        var phases=new List<Phase>();
        double? eventOffset=null;
        int? dropped=null;
        bool? closed=null;
        bool truncated=false;
        await using(var r=await query.ExecuteReaderAsync(ct))
        {
            var expected=0;
            while(await r.ReadAsync(ct))
            {
                if(snapshots.Count==10000){truncated=true;break;}
                var revision=r.GetInt32(0);
                if(revision>expected) missing.Add(expected);
                snapshots.Add((revision,JsonSerializer.Deserialize<JsonElement>(r.GetString(1))));
                expected=revision+1;
            }
            await r.NextResultAsync(ct);
            if(await r.ReadAsync(ct) && !r.IsDBNull(0) &&
                JsonSerializer.Deserialize<JsonElement>(r.GetString(0)) is {ValueKind:JsonValueKind.Array} steps)
                foreach(var p in steps.EnumerateArray())
                    if(Number(p,"sessionSeconds") is double at && p.TryGetProperty("phase",out var phase) && phase.ValueKind==JsonValueKind.String)
                        phases.Add(new(phase.GetString()!,at+historyOffset));
            await r.NextResultAsync(ct);
            if(await r.ReadAsync(ct))
            {
                eventOffset=r.GetInt64(0)-origin;
                dropped=r.GetInt32(1);closed=r.GetBoolean(2);
            }
        }
        var frames=await Frames(db,server,origin,end,ct);
        if(frames.Count>20000){frames.RemoveAt(20000);truncated=true;}
        var resources=await Resources(db,server,origin,end,ct);
        if(resources.Count>20000){resources.RemoveAt(20000);truncated=true;}
        var history=Intervals(snapshots);
        if(historyOffset!=0)
            for(int i=0;i<history.Count;i++)history[i]=history[i] with {From=history[i].From+historyOffset,At=history[i].At+historyOffset};
        return new(run,history,frames,resources,phases,truncated,eventOffset,dropped,closed,missing.ToArray());
    }

    // Session events and history can have different time origins. Align on the
    // recorded start of each stream. Never match by player name or world name.
    internal static async Task<IResult> Window(Guid server,Guid session,int from,int until,
        string? kind,int? after,bool? download,NpgsqlDataSource db,CancellationToken ct)
    {
        if(from<0 || until<=from || until-from>300 || after is <0 || kind?.Length>40 || kind?.Contains('\0')==true)
            return Results.BadRequest();
        await using var originQuery=db.CreateCommand("""
            SELECT min(started_at),min(started_at) FILTER (WHERE stream='session')
            FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND NOT EXISTS (
                SELECT FROM gc.deleted_sessions WHERE server_id=$1 AND mission_id=$2)
            """);
        originQuery.Parameters.AddWithValue(server);originQuery.Parameters.AddWithValue(session);
        long origin;
        long? eventsStart;
        await using(var reader=await originQuery.ExecuteReaderAsync(ct))
        {
            if(!await reader.ReadAsync(ct) || reader.IsDBNull(0))return Results.NotFound();
            origin=reader.GetInt64(0);eventsStart=reader.IsDBNull(1)?null:reader.GetInt64(1);
        }
        var offset=eventsStart-origin;
        var limit=download==true?5000:150;
        var items=new List<JsonElement>();
        int? next=null;
        if(offset.HasValue)
        {
            // Batches already record both ends of each sequence range. Use them to
            // seek the event primary key without reindexing years of events at deployment.
            // Older imports can lack the range metadata, so keep a per-session fallback.
            await using var query=db.CreateCommand("""
                WITH bounds AS (
                    SELECT CASE WHEN bool_and(first_sequence IS NOT NULL)
                                THEN min(first_sequence) END AS first,
                           CASE WHEN bool_and(last_sequence IS NOT NULL)
                                THEN max(last_sequence) END AS last
                    FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND stream='session'
                      AND (last_seconds IS NULL OR first_seconds IS NULL OR (last_seconds>=$3 AND first_seconds<$4))
                )
                SELECT sequence,CASE WHEN event_type='admin' THEN gc.named_admin_event(server_id,mission_id,detail::jsonb)::text ELSE detail END
                FROM gc.session_events CROSS JOIN bounds
                WHERE server_id=$1 AND mission_id=$2 AND session_seconds>=$3 AND session_seconds<$4 AND sequence>$5
                    AND sequence>=coalesce(bounds.first,0) AND sequence<=coalesce(bounds.last,2147483647)
                    AND ($6='' OR event_type=$6)
                ORDER BY sequence LIMIT $7
                """);
            query.Parameters.AddWithValue(server);query.Parameters.AddWithValue(session);
            query.Parameters.AddWithValue((double)(from-offset.Value));
            query.Parameters.AddWithValue((double)(until-offset.Value));
            query.Parameters.AddWithValue(after??-1);query.Parameters.AddWithValue(kind??"");query.Parameters.AddWithValue(limit+1);
            query.CommandTimeout=8;
            await using var r=await query.ExecuteReaderAsync(ct);
            int last=0,bytes=0;
            while(await r.ReadAsync(ct))
            {
                var row=r.GetString(1);
                bytes+=System.Text.Encoding.UTF8.GetByteCount(row);
                if(items.Count==limit || items.Count>0 && bytes>8*1024*1024){next=last;break;}
                items.Add(JsonSerializer.Deserialize<JsonElement>(row));last=r.GetInt32(0);
            }
        }
        var window=new {server,session,origin,from,until,kind,offset,items,after,next};
        if(download!=true)return Results.Ok(window);
        var report=await Read(db,server,session,ct);
        if(report is null) return Results.NotFound();
        var excerpt=new {window,report.Session,report.Dropped,report.Closed,report.MissingRevisions,report.Truncated,
            phases=report.Phases.Where(p=>p.At<until),
            history=report.History.Where(p=>p.From<until && p.At>=from),
            resources=report.Resources.Where(p=>p.At>=from && p.At<until),
            frames=report.Frames.Where(p=>p.At>=from && p.At<until)};
        return Results.File(JsonSerializer.SerializeToUtf8Bytes(excerpt,JsonSerializerOptions.Web),"application/json",
            $"session-{session:N}-{from}-{until}.json");
    }
}
