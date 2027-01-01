using System.Data;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static partial class GameRecords
{
    // Stream one identity at a time, using the same whole-mission clock and coverage
    // rules as profiles. No player-by-player requests, raw events or recording reads.
    public static async IAsyncEnumerable<object> Standings(NpgsqlDataSource db,long? since,long? before,
        [EnumeratorCancellation] CancellationToken ct=default)
    {
        await using var q=db.CreateCommand("""
            SELECT (CASE WHEN p.identity ~ '^[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$'
                         THEN lower(p.identity) ELSE p.identity END) COLLATE "C" AS player_id,
                   p.name,p.server_id,p.mission_id,b.started_at,b.finished,b.source_complete,
                   p.counters,p.details,p.recorded_combat,p.hit_regions
            FROM gc.mission_players p JOIN gc.mission_batches b USING(server_id,mission_id,revision)
            WHERE b.stream='stats' AND p.identity<>''
              AND ($1::bigint IS NULL OR b.started_at>=$1) AND ($2::bigint IS NULL OR b.started_at<$2)
              AND NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=p.server_id AND d.mission_id=p.mission_id)
            ORDER BY player_id,b.started_at DESC,p.server_id,p.mission_id
            """);
        q.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)since??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)before??DBNull.Value);
        await using var rows=await q.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct);
        string identity="",name="";
        PlayerService? stats=null;
        while(await rows.ReadAsync(ct))
        {
            var id=rows.GetString(0);
            if (stats==null || id!=identity)
            {
                if(stats!=null)yield return stats.Standing(identity,name);
                identity=id;
                name=rows.GetString(1);
                stats=new PlayerService(ranking:true);
            }
            var match=new PlayerService.Match(rows.GetGuid(2),rows.GetGuid(3),rows.GetInt64(4),null);
            var finished=rows.GetBoolean(5);
            var complete=rows.GetBoolean(6);
            using var counters=JsonDocument.Parse(rows.GetString(7));
            using var details=rows.IsDBNull(8)?null:rows.GetFieldValue<JsonDocument>(8);
            using var recorded=rows.IsDBNull(9)?null:rows.GetFieldValue<JsonDocument>(9);
            stats.Include(match,counters.RootElement,details?.RootElement??default,recorded?.RootElement??default,
                finished,complete,false);
            using var regions=rows.IsDBNull(10)?null:rows.GetFieldValue<JsonDocument>(10);
            if(regions!=null)stats.Regions.Include(regions.RootElement);
        }
        if(stats!=null)yield return stats.Standing(identity,name);
    }
}
