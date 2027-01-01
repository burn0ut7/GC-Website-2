using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
namespace GC.Infrastructure;

public static class MissionDetails
{
    // The private snapshot keeps recipient identities for distinct counts across roles.
    // A play report must never publish a patient's identity, even for older rows.
    internal static JsonNode? Report(string? json)
    {
        if (json is null) return null;
        var details=JsonNode.Parse(json);
        if (details is JsonObject root && root["assignments"] is JsonArray assignments)
            foreach (var item in assignments)
                if (item is JsonObject assignment && assignment["service"] is JsonObject service)
                    service.Remove("patients");
        return details;
    }

    internal static string Snapshot(JsonElement player)
    {
        var detail=new Dictionary<string,JsonElement>(2);
        if(player.TryGetProperty("assignments",out var assignments)) detail["assignments"]=assignments;
        if(player.TryGetProperty("roles",out var roles)) detail["roles"]=roles;
        return JsonSerializer.Serialize(detail);
    }

    // Recover details from immutable validated snapshots; never add revisions together.
    public static async Task Backfill(NpgsqlDataSource db,string archive,CancellationToken ct)
    {
        var items=new List<(Guid Server,Guid Mission,int Revision,string File,int Bytes,string Hash)>();
        await using(var q=db.CreateCommand("""
            SELECT DISTINCT p.server_id,p.mission_id,p.revision,r.archive_name,r.byte_count,r.sha256
            FROM gc.mission_players p JOIN gc.ingest_receipts r ON r.server_id=p.server_id AND r.recording_id=p.mission_id
                AND r.stream='stats' AND r.revision=p.revision AND r.status='projected'
            WHERE p.details IS NULL LIMIT 8
            """))
        {await using var r=await q.ExecuteReaderAsync(ct);while(await r.ReadAsync(ct))items.Add((r.GetGuid(0),r.GetGuid(1),r.GetInt32(2),r.GetString(3),r.GetInt32(4),r.GetString(5)));}
        foreach(var item in items)
        {
            var bytes=await ArchiveFiles.ReadVerified(archive,item.File,item.Bytes,item.Hash,LobbyBatch.MaximumBytes("stats"),ct);
            using var batch=LobbyBatch.Read(bytes);
            if(batch.Stream!="stats"||batch.Id!=item.Mission||batch.Revision!=item.Revision)throw new InvalidDataException("Statistics archive mismatch");
            await using var connection=await db.OpenConnectionAsync(ct);await using var tx=await connection.BeginTransactionAsync(ct);
            foreach(var p in batch.Root.GetProperty("players").EnumerateArray())
            {
                var details=Snapshot(p);
                var range=PlayerService.KillRange(p);
                await using var q=new NpgsqlCommand("""
                    UPDATE gc.mission_players SET details=$5::jsonb,
                        longest_kill_metres=CASE WHEN $6 THEN $7 ELSE longest_kill_metres END,
                        recorded_combat=CASE WHEN $6 THEN NULL ELSE recorded_combat END
                    WHERE server_id=$1 AND mission_id=$2 AND revision=$3 AND identity=$4 AND details IS NULL
                    """,connection,tx);
                q.Parameters.AddWithValue(item.Server);q.Parameters.AddWithValue(item.Mission);q.Parameters.AddWithValue(item.Revision);q.Parameters.AddWithValue(p.GetProperty("identity").GetString()!);q.Parameters.AddWithValue(details);
                q.Parameters.AddWithValue(range.Native);
                q.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Double,(object?)range.Metres??DBNull.Value);
                await q.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
    }
}
