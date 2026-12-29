using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

// The server's GC Missions Dev pack contains the complete set of installed
// scenario headers. No content archives, user files or game processes are opened.
public static class ScenarioInventory
{
    public const string Addon = "62D55563549DA97C";
    public sealed record Observation(Guid CatalogId, bool Installed, DateTime? AddedAt, DateTime? ReturnedAt, bool IdentityChanged);

    public static async Task<HashSet<string>> RecentMods(NpgsqlDataSource db,Guid server,string[] ids,CancellationToken ct)
    {
        // The first complete scan establishes a baseline. Reinstalling or
        // updating an existing Workshop ID never resets its arrival date.
        await using var command=db.CreateCommand("""
            WITH added AS (
                INSERT INTO gc.server_mod_first_seen(server_id,addon_id,added_at)
                SELECT $1,id,CASE WHEN EXISTS(SELECT FROM gc.server_mod_first_seen WHERE server_id=$1) THEN now() END
                FROM unnest($2::text[]) id ON CONFLICT DO NOTHING RETURNING addon_id,added_at
            )
            SELECT addon_id FROM added WHERE added_at IS NOT NULL
            UNION ALL SELECT addon_id FROM gc.server_mod_first_seen
            WHERE server_id=$1 AND addon_id=ANY($2) AND added_at>=now()-interval '30 days'
            """);
        command.Parameters.AddWithValue(server);
        command.Parameters.AddWithValue(ids);
        var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var row=await command.ExecuteReaderAsync(ct);
        while(await row.ReadAsync(ct)) result.Add(row.GetString(0));
        return result;
    }

    // Only read the observed RDBC 7 layout. Each path is length-prefixed, UTF-8
    // and NUL-terminated, with a six-byte type field before the resource GUID.
    public static Dictionary<string,string> ReadIndex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <48 or >5_000_000 || !bytes.StartsWith("FORM"u8) || !bytes.Slice(8,4).SequenceEqual("RDBC"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[4..])!=bytes.Length-8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..])!=7)
            throw new InvalidDataException("Unsupported GC resource index");
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids=new Dictionary<string,string>(StringComparer.Ordinal);
        var utf8=new UTF8Encoding(false,true);
        for (int i=16; i<=bytes.Length-9; i++)
        {
            if (bytes[i] is not (byte)'M' and not (byte)'m' ||
                !bytes.Slice(i,9).SequenceEqual("Missions/"u8) && !bytes.Slice(i,9).SequenceEqual("missions/"u8)) continue;
            var size=BinaryPrimitives.ReadInt32LittleEndian(bytes[(i-4)..]);
            if (size is <15 or >528 || size>bytes.Length-i || bytes[i+size-1]!=0) continue;
            var raw=bytes.Slice(i,size-1);
            if (raw.Contains((byte)0)) continue;
            var path=utf8.GetString(raw);
            if (!path.EndsWith(".conf",StringComparison.OrdinalIgnoreCase)) continue;
            var tail=bytes[(i+size)..];
            if (tail.Length<14 || tail[0]!=6 || tail.Slice(1,5).IndexOfAnyExcept((byte)0)>=0 ||
                path.Any(char.IsControl) || path.Contains('\\') || path.Split('/').Any(p=>p is "" or "." or ".."))
                throw new InvalidDataException("Unexpected mission record");
            var guid=BinaryPrimitives.ReadUInt64LittleEndian(tail[6..]);
            if (guid==0 || !paths.Add(path) || !ids.TryAdd(guid.ToString("X16"),path))
                throw new InvalidDataException("Ambiguous mission resource");
        }
        if (ids.Count==0) throw new InvalidDataException("Missing mission resources");
        return ids.Where(p=>!p.Value.Equals("Missions/0_LobbyHeader_Base.conf",StringComparison.OrdinalIgnoreCase))
            .ToDictionary(p=>p.Key,p=>p.Value);
    }

    public static async Task<List<Observation>> Observe(NpgsqlDataSource db, Guid server,
        IReadOnlyDictionary<string,string> inventory, CancellationToken ct)
    {
        if (server==Guid.Empty || inventory.Count==0) throw new InvalidDataException("Missing server inventory");
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using (var guard=new NpgsqlCommand("SELECT pg_advisory_xact_lock(714824121)",conn,tx))
            await guard.ExecuteNonQueryAsync(ct);
        var catalog=new List<(Guid Id,string Guid,string Path)>();
        await using (var cmd=new NpgsqlCommand("""
            SELECT id,scenario_guid,scenario_path FROM gc.catalog_missions
            WHERE listed AND available AND repository=$1 AND scenario_guid ~ '^[0-9A-F]{16}$'
            """,conn,tx))
        {
            cmd.Parameters.AddWithValue(MissionVoting.LocalRepository);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) catalog.Add((reader.GetGuid(0),reader.GetString(1),reader.GetString(2)));
        }
        bool Matches(string guid,string path) => inventory.TryGetValue(guid,out var current)
            && path.Equals(current,StringComparison.OrdinalIgnoreCase);
        var known=new Dictionary<string,(string Path,bool Baseline,bool Replaced,DateTime First,DateTime? Return,bool Present)>();
        await using (var cmd=new NpgsqlCommand("""
            SELECT scenario_guid,scenario_path,baseline,replaced_id,first_seen_at,returned_at,present
            FROM gc.server_mission_inventory WHERE server_id=$1 AND addon_id=$2
            """,conn,tx))
        {
            cmd.Parameters.AddWithValue(server);
            cmd.Parameters.AddWithValue(Addon);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) known.Add(reader.GetString(0),(reader.GetString(1),reader.GetBoolean(2),
                reader.GetBoolean(3),reader.GetDateTime(4),reader.IsDBNull(5)?null:reader.GetDateTime(5),reader.GetBoolean(6)));
        }
        // A failed scan must never turn every mission into a removal or a new arrival.
        var previous=known.Values.Count(v=>v.Present);
        var matches=catalog.Count(m=>Matches(m.Guid,m.Path));
        if (catalog.Count==0 || matches<catalog.Count*.85 || inventory.Count<previous*.85)
            throw new InvalidDataException("Mission inventory needs review");
        if (previous!=inventory.Count || inventory.Any(p=>!known.TryGetValue(p.Key,out var v) || !v.Present || v.Path!=p.Value))
        {
            await using var cmd=new NpgsqlCommand("""
                WITH scan AS MATERIALIZED (SELECT key,value FROM jsonb_each_text($3)),
                saved AS (
                    INSERT INTO gc.server_mission_inventory AS old
                        (server_id,addon_id,scenario_guid,scenario_path,baseline,replaced_id)
                    SELECT $1,$2,key,value,$4,EXISTS(
                        SELECT FROM gc.server_mission_inventory earlier
                        WHERE earlier.server_id=$1 AND earlier.addon_id=$2
                          AND lower(earlier.scenario_path)=lower(value) AND earlier.scenario_guid<>key)
                    FROM scan
                    ON CONFLICT (server_id,addon_id,scenario_guid) DO UPDATE SET
                        scenario_path=excluded.scenario_path,present=true,
                        returned_at=CASE WHEN old.present THEN old.returned_at ELSE now() END
                    WHERE NOT old.present OR old.scenario_path<>excluded.scenario_path
                    RETURNING scenario_guid,scenario_path,baseline,replaced_id,first_seen_at,returned_at
                ), removed AS (
                    UPDATE gc.server_mission_inventory SET present=false
                    WHERE server_id=$1 AND addon_id=$2 AND present AND scenario_guid NOT IN (SELECT key FROM scan)
                )
                SELECT * FROM saved
                """,conn,tx);
            cmd.Parameters.AddWithValue(server);
            cmd.Parameters.AddWithValue(Addon);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(inventory));
            cmd.Parameters.AddWithValue(known.Count==0);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) known[reader.GetString(0)]=(reader.GetString(1),reader.GetBoolean(2),
                reader.GetBoolean(3),reader.GetDateTime(4),reader.IsDBNull(5)?null:reader.GetDateTime(5),true);
        }
        await tx.CommitAsync(ct);
        return catalog.Select(m=>{
            if (!Matches(m.Guid,m.Path)) return new Observation(m.Id,false,null,null,false);
            var h=known[m.Guid];
            return new Observation(m.Id,true,h.Baseline || h.Replaced ? null : h.First,h.Return,h.Replaced);
        }).ToList();
    }
}
