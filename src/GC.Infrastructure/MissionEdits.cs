using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class MissionEdits
{
    public sealed record Input(string Version, JsonElement Changes, string[] Reset, string[] Remove, string[] Restore);
    public sealed record Play(string Key, string Status, string? Date, int Credit, bool Removed);
    public sealed record State(string Version, string[] Overrides, List<Play> Plays, JsonElement Fields);
    private const string VersionSql = "md5(jsonb_build_array(source_hash,staff_patch,hidden_plays,updated_at)::text)";

    public static async Task<State?> Read(NpgsqlDataSource db, Guid id, CancellationToken ct)
    {
        await using var q=db.CreateCommand($"""
            SELECT {VersionSql},ARRAY(SELECT jsonb_object_keys(staff_patch)),hidden_plays,
                jsonb_build_object('name',name,'author',author,'description',description,'maxPlayers',max_players,
                    'missionType',d->'missionType','map',d->'map','minPlayers',d->'minPlayers','era',d->'era',
                    'startTime',d->'startTime','tags',d->'tags','objectives',d->'objectives','assetTypes',d->'assetTypes')
            FROM gc.catalog_missions CROSS JOIN LATERAL (SELECT metadata->'data' d) data WHERE id=@mission;
            SELECT server_id::text||'/'||mission_id::text,play_status,to_timestamp(started_at) AT TIME ZONE 'UTC',
                counted::int FROM ({MissionHistory.AllRecords}) s WHERE catalog_id=@mission
            UNION ALL
            SELECT 'legacy/'||p.source_id||'/'||p.event_id,'legacy',p.played_at AT TIME ZONE 'UTC',1
            FROM gc.catalog_legacy l JOIN gc.legacy_mission_plays p USING(game,source_id) WHERE l.catalog_id=@mission
            UNION ALL
            SELECT 'prior/'||source_id,'prior',prior_last_day::timestamp,prior_plays
            FROM gc.catalog_legacy WHERE catalog_id=@mission AND prior_plays>0 ORDER BY 3 DESC NULLS LAST
            """);
        q.Parameters.AddWithValue("mission",id);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        var hidden=r.GetFieldValue<string[]>(2).ToHashSet();
        var state=new State(r.GetString(0),r.GetFieldValue<string[]>(1),[],JsonSerializer.Deserialize<JsonElement>(r.GetString(3)));
        await r.NextResultAsync(ct);
        while(await r.ReadAsync(ct))
        {
            var key=r.GetString(0);
            var status=r.GetString(1);
            state.Plays.Add(new(key,status,r.IsDBNull(2)?null:r.GetDateTime(2).ToString(status=="prior"?"yyyy-MM-dd":"yyyy-MM-dd HH:mm:ss 'UTC'"),
                r.GetInt32(3),hidden.Contains(key)));
        }
        return state;
    }

    private static JsonNode? Field(string key, JsonElement value)
    {
        if(key is "minPlayers" or "maxPlayers")
        {
            if(value.ValueKind==JsonValueKind.Null)return null;
            if(value.ValueKind!=JsonValueKind.Number || !value.TryGetInt32(out var n) || n is <1 or >10000)
                throw new ArgumentException("Player counts must be between 1 and 10,000.");
            return n;
        }
        if(key is "tags" or "objectives" or "assetTypes")
        {
            if(value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()>64)throw new ArgumentException("Use up to 64 labels per category.");
            var labels=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var item in value.EnumerateArray())
            {
                if(item.ValueKind!=JsonValueKind.String || item.GetString()!.Trim() is not {Length: >0 and <=80} tag || tag.Any(char.IsControl))
                    throw new ArgumentException("Use labels of 1 to 80 characters.");
                labels.Add(tag);
            }
            return JsonSerializer.SerializeToNode(labels);
        }
        if(key is not ("name" or "author" or "description" or "missionType" or "era" or "startTime" or "map")
            || value.ValueKind!=JsonValueKind.String)throw new ArgumentException("Unknown mission field.");
        var text=value.GetString()!.Trim();
        if(text.Contains('\0') || text.Length>(key=="description"?20000:200) || (key=="name" && text==""))
            throw new ArgumentException("Enter a mission name and check field lengths.");
        if(key=="missionType" && !MissionCategories.Types.Contains(text))throw new ArgumentException("Unknown mission type.");
        return text=="" && key is ("map" or "era" or "startTime") ? null : text;
    }

    public static async Task<bool> Save(NpgsqlDataSource db, Guid id, Guid user, Input input, CancellationToken ct)
    {
        if(input.Changes.ValueKind!=JsonValueKind.Object || input.Reset==null || input.Remove==null || input.Restore==null)
            throw new ArgumentException("Missing edit details.");
        var patch=new JsonObject();
        foreach(var field in input.Changes.EnumerateObject())patch[field.Name]=Field(field.Name,field.Value);
        var current=await Read(db,id,ct);
        if(current==null || current.Version!=input.Version)return false;
        if(input.Reset.Except(current.Overrides).Any() || input.Remove.Except(current.Plays.Where(p=>!p.Removed).Select(p=>p.Key)).Any()
            || input.Restore.Except(current.Plays.Where(p=>p.Removed).Select(p=>p.Key)).Any())
            throw new ArgumentException("Unknown play or override.");
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var q=new NpgsqlCommand($"""
            UPDATE gc.catalog_missions SET staff_patch=(staff_patch - $1::text[]) || $2,
                hidden_plays=ARRAY(SELECT unnest(hidden_plays || $3::text[]) EXCEPT SELECT unnest($4::text[])),
                edited_by=$5,updated_at=now()
            WHERE id=$6 AND {VersionSql}=$7
            RETURNING coalesce((metadata->'data'->>'minPlayers')::int > max_players,false)
            """,conn,tx);
        q.Parameters.AddWithValue(input.Reset);
        q.Parameters.AddWithValue(NpgsqlDbType.Jsonb,patch.ToJsonString());
        q.Parameters.AddWithValue(input.Remove);
        q.Parameters.AddWithValue(input.Restore);
        q.Parameters.AddWithValue(user);
        q.Parameters.AddWithValue(id);
        q.Parameters.AddWithValue(input.Version);
        if(await q.ExecuteScalarAsync(ct) is not bool invalid)return false;
        if(invalid)throw new ArgumentException("Minimum players cannot exceed maximum players.");
        await tx.CommitAsync(ct);
        return true;
    }
}
