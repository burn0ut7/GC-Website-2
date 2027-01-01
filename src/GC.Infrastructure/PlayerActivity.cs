using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static partial class GameRecords
{
    // Start with the player's own missions, then use the actor and target indexes.
    // Work with sequence numbers while paging. Only the visible page needs payloads.
    public static async Task<object?> Activity(NpgsqlDataSource db,string identity,CancellationToken ct,
        string? kind,string? search,string? cursor,long? since=null,long? before=null,Guid? server=null,Guid? session=null,string? opponent=null,
        bool inspectedMission=false)
    {
        if(string.IsNullOrWhiteSpace(identity) || identity.Length>256 || search?.Length>100 || opponent?.Length is 0 or >256 ||
            kind is not (null or "outcomes" or "kills" or "deaths" or "dealt" or "received" or "all") ||
            session.HasValue!=server.HasValue || (session.HasValue && (since.HasValue || before.HasValue)) ||
            since is <0 or >253402300799 || before is <0 or >253402300799 || since>=before)return null;
        long started=long.MaxValue;
        Guid host=Guid.Empty,mission=Guid.Empty;
        int sequence=int.MaxValue;
        if(cursor!=null && (cursor.Length>110 || cursor.Split('.') is not [var stamp,var a,var b,var order] ||
            !long.TryParse(stamp,out started) || started<0 || !Guid.TryParseExact(a,"N",out host) ||
            !Guid.TryParseExact(b,"N",out mission) || !int.TryParse(order,out sequence) || sequence<1))return null;

        // These fragments are static predicates. No query text comes from the caller.
        var filter=kind switch {
            "kills"=>"e.event_type IN ('kill','aiKill','teamKill') AND e.actor=p.identity AND e.target<>p.identity",
            "deaths"=>"e.event_type IN ('kill','death','teamKill') AND e.target=p.identity",
            "dealt"=>"e.event_type='damage' AND e.actor=p.identity AND e.target<>p.identity",
            "received"=>"e.event_type='damage' AND e.target=p.identity",
            "all"=>"e.event_type IN ('damage','kill','aiKill','death','teamKill') AND (e.actor=p.identity OR e.target=p.identity)",
            _=>"e.event_type IN ('kill','aiKill','death','teamKill') AND (e.actor=p.identity OR e.target=p.identity)"
        };
        if(kind is "received" or "dealt")
            filter+=" AND e.detail::jsonb @? '$ ? (@.damageType == 3 && @.reportedDamage > 0)'";
        var find=string.IsNullOrWhiteSpace(search)?"":"""
            AND strpos(lower(concat_ws(' ',e.actor,e.target,e.detail::json->>'actorName',
                e.detail::json->>'targetName',e.detail::json->>'actorPrefab',e.detail::json->>'targetPrefab',
                e.detail::json->>'weapon')),lower($13))>0
            """;
        await using var query=db.CreateCommand($"""
            WITH runs AS (
                SELECT p.server_id,p.mission_id,p.identity,b.started_at,p.revision
                {Appearances(inspectedMission && session.HasValue)}
                  AND ($5::uuid IS NULL OR (p.server_id=$5 AND p.mission_id=$6::uuid))
                  AND (b.started_at,p.server_id,p.mission_id)<=($7,$8,$9)
                ORDER BY b.started_at DESC,p.server_id DESC,p.mission_id DESC
            ), page AS MATERIALIZED (
                SELECT p.*,event.sequence FROM runs p CROSS JOIN LATERAL (
                    SELECT e.sequence FROM gc.session_events e
                    WHERE e.server_id=p.server_id AND e.mission_id=p.mission_id AND {filter}
                      AND (e.actor<>'' AND e.actor=p.identity OR e.target<>'' AND e.target=p.identity)
                      AND ($12::text IS NULL OR (CASE WHEN e.target=p.identity THEN e.actor ELSE e.target END)=$12)
                      AND e.sequence<CASE WHEN p.server_id=$8 AND p.mission_id=$9 THEN $10::bigint ELSE 2147483648 END
                      {find}
                    ORDER BY e.sequence DESC LIMIT $11
                ) event
                ORDER BY p.started_at DESC,p.server_id DESC,p.mission_id DESC,event.sequence DESC LIMIT $11
            )
            SELECT page.server_id,page.mission_id,page.started_at,page.sequence,e.session_seconds,e.event_type,
                e.actor,e.target,e.target=page.identity,stats.hit_locations->>(page.sequence::text),
                coalesce(nullif(ed.fields->>'missionName',''),nullif(h.header::json->>'missionName',''),stats.world),e.detail
            FROM page JOIN gc.session_events e USING(server_id,mission_id,sequence)
            JOIN gc.mission_batches stats USING(server_id,mission_id,revision)
            LEFT JOIN gc.session_edits ed USING(server_id,mission_id)
            LEFT JOIN LATERAL (
                SELECT header FROM gc.mission_batches h WHERE h.server_id=page.server_id
                    AND h.mission_id=page.mission_id AND h.stream='history' ORDER BY revision DESC LIMIT 1
            ) h ON true
            WHERE stats.stream='stats'
            ORDER BY page.started_at DESC,page.server_id DESC,page.mission_id DESC,page.sequence DESC
            """);
        Scope(query,identity,since,before);
        query.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server??DBNull.Value);
        query.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)session??DBNull.Value);
        query.Parameters.AddWithValue(started);
        query.Parameters.AddWithValue(host);
        query.Parameters.AddWithValue(mission);
        query.Parameters.AddWithValue(sequence);
        // Leave room for the other panels on a participant's overview.
        int size=session.HasValue?8:25;
        query.Parameters.AddWithValue(size+1);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)opponent??DBNull.Value);
        if(find.Length>0)query.Parameters.AddWithValue(search!.Trim());
        await using var rows=await query.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,ct);
        var events=new List<object>();
        string? last=null;
        while(await rows.ReadAsync(ct))
        {
            if(events.Count==size)return new {events,next=last};
            var s=rows.GetGuid(0);var m=rows.GetGuid(1);var time=rows.GetInt64(2);var seq=rows.GetInt32(3);
            var seconds=rows.GetDouble(4);var type=rows.GetString(5);
            var actor=rows.GetString(6);var target=rows.GetString(7);var incoming=rows.GetBoolean(8);
            var region=rows.IsDBNull(9)?null:rows.GetString(9);
            var title=rows.GetString(10);
            using var doc=JsonDocument.Parse(rows.GetString(11));
            var data=doc.RootElement;
            string? Text(string key)=>data.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString():null;
            double? Number(string key)=>data.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.Number &&
                v.TryGetDouble(out var value) && double.IsFinite(value)?value:null;
            string side=incoming?"actor":"target";
            // Only direct damage carries its own region. Never read a location
            // from the death payload or substitute a nearby hit for missing credit.
            if(type=="damage" && Number("damageType")==3 && Number("reportedDamage")>0 && HitRegions.Known(Text("hitRegion")))
                region=Text("hitRegion");
            events.Add(new {
                match=new PlayerService.Match(s,m,time,title),sequence=seq,seconds,type,incoming,region,
                other=incoming?actor:target,name=Text(side+"Name"),kind=Text(side+"Kind"),unit=Text(side+"Prefab"),
                damage=type=="damage"?Number("reportedDamage"):null,weapon=Text("weapon"),
                distance=Number("distanceMetres") is double metres && metres>=0?(double?)metres:null,
                kinetic=Number("damageType")==3,credit=Text("creditSource"),
                friendly=Number("relation") is 16 or 32 ||
                    data.TryGetProperty("friendly",out var friendly) && friendly.ValueKind==JsonValueKind.True
            });
            last=$"{time}.{s:N}.{m:N}.{seq}";
        }
        return new {events,next=(string?)null};
    }
}
