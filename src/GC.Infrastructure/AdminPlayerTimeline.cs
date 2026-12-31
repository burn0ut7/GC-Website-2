using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

// All timestamps are Unix seconds. A missing observation is different from
// a measured empty server. Never connect the last sample of one host to another.
public static class AdminPlayerTimeline
{
    public sealed record Mission(Guid Session,Guid? MissionId,string Name,long Start,long End);
    public sealed record Segment(long From,long Until,int Players);
    public sealed record Server(Guid Id,string? Name,List<Mission> Missions,List<Segment> Segments);
    public sealed record Report(long ObservedUntil,List<Server> Servers);

    // Take exactly one cumulative stats revision per run. Stats begin on first
    // connection, history on world load, and session events have their own epoch.
    // Include runs already underway at the left edge, even after a midnight rollover.
    private static readonly string MissionsSql=$"""
        WITH clocks AS (
            SELECT server_id,mission_id,min(started_at) started_at,
                max(revision) FILTER(WHERE stream='stats') stats,
                max(revision) FILTER(WHERE stream='history') history,
                max(started_at+ceil(last_seconds)::bigint) last_event
            FROM gc.mission_batches WHERE started_at<$2
            GROUP BY server_id,mission_id
        ), bounds AS (
            SELECT c.server_id,c.mission_id,c.started_at,st.started_at stats_at,st.header stats_header,
                greatest(c.started_at,c.last_event,nullif(h.header::jsonb->>'endedAt','0')::bigint,
                    h.started_at+ceil((h.header::jsonb->>'observedSeconds')::float8)::bigint,
                    st.started_at+ceil((st.header::jsonb->>'durationSeconds')::float8)::bigint) AS last_seen
            FROM clocks c
            LEFT JOIN gc.mission_batches h ON h.server_id=c.server_id AND h.mission_id=c.mission_id
                AND h.stream='history' AND h.revision=c.history
            LEFT JOIN gc.mission_batches st ON st.server_id=c.server_id AND st.mission_id=c.mission_id
                AND st.stream='stats' AND st.revision=c.stats
            WHERE NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=c.server_id AND d.mission_id=c.mission_id)
        ), relevant AS MATERIALIZED (
            SELECT * FROM bounds WHERE last_seen>$1 OR started_at>=$1
        ), linked AS ({MissionSessionLinks.WithSessions("SELECT server_id,mission_id,started_at FROM relevant")})
        SELECT s.server_id,s.mission_id,m.id,coalesce(nullif(s.metadata->>'missionName',''),m.name,
                nullif(s.world_resource,''),'Unnamed session'),s.started_at,
            least(greatest(r.last_seen,s.started_at+1),
                lead(s.started_at) OVER (PARTITION BY s.server_id ORDER BY s.started_at,s.mission_id),$2),
            nullif(s.metadata->>'serverName',''),r.stats_at,r.stats_header,snapshots.points
        FROM linked s JOIN relevant r USING(server_id,mission_id)
        LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
        LEFT JOIN LATERAL (
            SELECT jsonb_agg(jsonb_build_array(b.started_at+floor((b.header::jsonb->>'observedSeconds')::float8)::bigint,
                b.header::jsonb->'connectedPlayers') ORDER BY b.revision)::text points
            FROM gc.mission_batches b WHERE b.server_id=s.server_id AND b.mission_id=s.mission_id AND b.stream='history'
                AND b.header::jsonb->>'connectedPlayers' IS NOT NULL
        ) snapshots ON true
        ORDER BY s.server_id,s.started_at,s.mission_id
        """;

    private const string SamplesSql="""
        SELECT DISTINCT ON (server_id,at) server_id,at,players,process_started_at FROM (
            SELECT server_id,floor(extract(epoch FROM measured_at))::bigint at,players,process_started_at,measured_at,1 priority
            FROM gc.server_resource_samples WHERE measured_at>=to_timestamp($1) AND measured_at<to_timestamp($2) AND players IS NOT NULL
            UNION ALL
            SELECT server_id,floor(extract(epoch FROM measured_at))::bigint,players,process_started_at,measured_at,2
            FROM gc.server_performance WHERE measured_at>=to_timestamp($1) AND measured_at<to_timestamp($2) AND players IS NOT NULL
        ) observations ORDER BY server_id,at,priority,measured_at DESC
        """;

    private static void Append(List<Segment> spans,long from,long until,int count)
    {
        if(until<=from)return;
        if(spans.Count>0 && spans[^1].Until==from && spans[^1].Players==count)
            spans[^1]=spans[^1] with {Until=until};
        else spans.Add(new(from,until,count));
    }

    // Splice lower-resolution observations into gaps only. Each input is a
    // sorted list of disjoint half-open spans. Never sum duplicate recordings.
    internal static List<Segment> Overlay(List<Segment> primary,List<Segment> fallback)
    {
        if(primary.Count==0)return fallback;
        if(fallback.Count==0)return primary;
        List<Segment> result=[];
        var i=0;
        long covered=long.MinValue;
        foreach(var span in primary)
        {
            while(i<fallback.Count && fallback[i].From<span.From)
            {
                var other=fallback[i];
                Append(result,Math.Max(covered,other.From),Math.Min(span.From,other.Until),other.Players);
                if(other.Until>span.From)break;
                i++;
            }
            Append(result,span.From,span.Until,span.Players);
            covered=span.Until;
        }
        for(;i<fallback.Count;i++)
            Append(result,Math.Max(covered,fallback[i].From),fallback[i].Until,fallback[i].Players);
        return result;
    }

    private sealed class Track(Guid id,long from,long until)
    {
        public string? Name;
        public readonly List<Mission> Missions=[];
        private readonly List<Segment> population=[],history=[],samples=[];
        private (long At,int Players,DateTime Process)? lastSample;

        public void Population(long clock,long end,string header)
        {
            using var doc=JsonDocument.Parse(header);
            var root=doc.RootElement;
            if(!root.TryGetProperty("population",out var changes) || changes.ValueKind!=JsonValueKind.Array ||
                !root.TryGetProperty("durationSeconds",out var duration) || duration.ValueKind!=JsonValueKind.Number ||
                !duration.TryGetDouble(out var length))return;
            var stop=Math.Min(end,clock+(long)Math.Ceiling(length));
            long previous=clock;
            int? value=null;
            foreach(var change in changes.EnumerateArray())
            {
                if(change.ValueKind!=JsonValueKind.Object || !change.TryGetProperty("fromSeconds",out var offset) ||
                    offset.ValueKind!=JsonValueKind.Number || !offset.TryGetDouble(out var seconds) ||
                    !change.TryGetProperty("players",out var count) || count.ValueKind!=JsonValueKind.Number ||
                    !count.TryGetInt32(out var n) || n<0 || seconds<0 || seconds>length)continue;
                long at=clock+(long)Math.Floor(seconds);
                if(at<previous)continue;
                if(value.HasValue)Append(population,Math.Max(from,previous),Math.Min(at,stop),value.Value);
                previous=at;
                value=n;
                if(at>=stop)return;
            }
            if(value.HasValue)Append(population,Math.Max(from,previous),stop,value.Value);
        }

        public void History(long end,string json)
        {
            using var doc=JsonDocument.Parse(json);
            (long At,int Players)? previous=null;
            foreach(var row in doc.RootElement.EnumerateArray())
            {
                if(row[0].ValueKind!=JsonValueKind.Number || !row[0].TryGetInt64(out var at) ||
                    row[1].ValueKind!=JsonValueKind.Number || !row[1].TryGetInt32(out var n) || n<0)continue;
                if(previous is {} last)
                {
                    if(at<last.At)continue;
                    Append(history,Math.Max(from,last.At),Math.Min(end,at-last.At<=90?at:last.At+1),last.Players);
                }
                previous=(at,n);
            }
            if(previous is {} final)Append(history,Math.Max(from,final.At),Math.Min(end,final.At+1),final.Players);
        }

        public void Observe(long at,int players,DateTime process)
        {
            if(lastSample is {} last)
                Append(samples,last.At,last.Process==process && at-last.At<=25?at:last.At+1,last.Players);
            lastSample=(at,players,process);
        }

        public Server Build()
        {
            if(lastSample is {} last)Append(samples,last.At,Math.Min(until,last.At+1),last.Players);
            return new(id,Name,Missions,Overlay(population,Overlay(samples,history)));
        }
    }

    public static async Task<Report> Read(NpgsqlDataSource db,long from,long until,CancellationToken ct)
    {
        var end=Math.Min(until,DateTimeOffset.UtcNow.ToUnixTimeSeconds()+1);
        if(end<=from)return new(end,[]);
        Dictionary<Guid,Track> tracks=[];
        Track Host(Guid id)
        {
            if(!tracks.TryGetValue(id,out var track))tracks.Add(id,track=new(id,from,end));
            return track;
        }
        await using var batch=db.CreateBatch();
        batch.Timeout=12;
        foreach(var sql in new[]{MissionsSql,SamplesSql})
        {
            var query=new NpgsqlBatchCommand(sql);
            query.Parameters.AddWithValue(from);
            query.Parameters.AddWithValue(end);
            batch.BatchCommands.Add(query);
        }
        await using var rows=await batch.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
        {
            var host=Host(rows.GetGuid(0));
            var stop=rows.GetInt64(5);
            host.Missions.Add(new(rows.GetGuid(1),rows.IsDBNull(2)?null:rows.GetGuid(2),rows.GetString(3),rows.GetInt64(4),stop));
            if(!rows.IsDBNull(6))host.Name=rows.GetString(6);
            if(!rows.IsDBNull(7))host.Population(rows.GetInt64(7),stop,rows.GetString(8));
            if(!rows.IsDBNull(9))host.History(stop,rows.GetString(9));
        }
        await rows.NextResultAsync(ct);
        while(await rows.ReadAsync(ct))
            Host(rows.GetGuid(0)).Observe(rows.GetInt64(1),rows.GetInt32(2),rows.GetDateTime(3));
        return new(end,tracks.Values.Select(t=>t.Build()).OrderByDescending(s=>s.Segments.Max(x=>(int?)x.Players)??-1)
            .ThenByDescending(s=>s.Missions.Count).ThenBy(s=>s.Id).ToList());
    }
}
