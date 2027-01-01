using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class SessionEdits
{
    public sealed record Commander(int? OriginalIndex, string Name, string? Identity, string? Faction);
    public sealed record Edit(string EditTag, string? Outcome, string[]? WinningFactions, Commander[]? Commanders, string? Grade = null);
    public enum Result { Saved, Missing, Conflict, Invalid }

    public static async Task<Result> Save(NpgsqlDataSource db, Guid server, Guid mission, Guid user, Edit edit, CancellationToken token)
    {
        var fields = new JsonObject();
        if (edit.Outcome != null || edit.WinningFactions != null)
        {
            if (edit.Outcome is not ("victory" or "defeat" or "failed" or "draw" or "complete" or "unknown") ||
                edit.WinningFactions is not { Length: <= 128 } winners ||
                (edit.Outcome == "victory") != (winners.Length > 0) ||
                winners.Any(key => !Valid(key)) || winners.Distinct().Count() != winners.Length)
                return Result.Invalid;
            fields["outcome"] = edit.Outcome;
            fields["winningFactions"] = System.Text.Json.JsonSerializer.SerializeToNode(winners);
        }
        if (edit.Grade != null && (edit.Grade is not ("normal" or "decisive" or "pyrrhic") ||
            edit.Outcome is not ("victory" or "defeat"))) return Result.Invalid;
        if (edit.Commanders is { Length: > 128 } || (fields.Count == 0 && edit.Commanders == null)) return Result.Invalid;
        await using var connection = await db.OpenConnectionAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        if (await SessionDeletion.LockAndCheck(connection, tx, server, mission, token)) return Result.Missing;
        await using var read = new NpgsqlCommand($"""
            SELECT metadata,md5(coalesce(metadata::text,'')) FROM ({MissionSessionLinks.Query}) s WHERE server_id=$1 AND mission_id=$2
            """, connection, tx);
        read.Parameters.AddWithValue(server);
        read.Parameters.AddWithValue(mission);
        JsonNode? meta;
        await using (var reader = await read.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return Result.Missing;
            if (reader.GetString(1) != edit.EditTag) return Result.Conflict;
            meta = reader.IsDBNull(0) ? null : JsonNode.Parse(reader.GetString(0));
        }
        if (edit.Outcome != null)
        {
            // A corrected result supersedes the recorded grades. Commander-only edits leave them intact.
            var prefix = edit.Grade switch { "decisive" => "Decisive ", "pyrrhic" => "Pyrrhic ", _ => "" };
            var win = prefix == "" ? "Victory" : prefix + "victory";
            var loss = prefix == "" ? "Defeat" : prefix + "defeat";
            var labels = new JsonObject();
            if (edit.Outcome is "victory" or "defeat" or "draw")
            {
                if (meta?["factionResults"] is JsonObject previous)
                    foreach (var team in previous) labels[team.Key] = edit.Outcome == "draw" ? "Draw" : loss;
                foreach (var key in edit.WinningFactions!) labels[key] = win;
            }
            fields["outcomeLabel"] = edit.Outcome switch { "victory" => win, "defeat" => loss, "draw" => "Draw", _ => null };
            fields["factionResults"] = labels;
            fields["endTitle"] = null;
        }
        if (edit.Commanders is {} commanders)
        {
            var previous = meta?["commanders"] as JsonArray;
            var used = new HashSet<int>();
            var updated = new JsonArray();
            foreach (var commander in commanders)
            {
                if (commander == null || !Valid(commander.Name) || (commander.Identity != null && !Valid(commander.Identity)) ||
                    (commander.Faction != null && !Valid(commander.Faction))) return Result.Invalid;
                var entry = new JsonObject();
                if (commander.OriginalIndex is int i)
                {
                    if (previous == null || i < 0 || i >= previous.Count || !used.Add(i) || previous[i] is not JsonObject original) return Result.Invalid;
                    entry = (JsonObject)original.DeepClone();
                    if ((string?)entry["faction"] != commander.Faction) entry.Remove("factionName");
                }
                entry["name"] = commander.Name;
                entry["identity"] = commander.Identity;
                entry["faction"] = commander.Faction;
                updated.Add(entry);
            }
            fields["commanders"] = updated;
        }
        await using var write = new NpgsqlCommand("""
            INSERT INTO gc.session_edits(server_id,mission_id,fields,edited_by) VALUES ($1,$2,$3,$4)
            ON CONFLICT (server_id,mission_id) DO UPDATE SET fields=gc.session_edits.fields || excluded.fields,
                edited_by=excluded.edited_by,edited_at=now()
            """, connection, tx);
        write.Parameters.AddWithValue(server);
        write.Parameters.AddWithValue(mission);
        write.Parameters.AddWithValue(NpgsqlDbType.Jsonb,fields.ToJsonString());
        write.Parameters.AddWithValue(user);
        await write.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return Result.Saved;
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        value == value.Trim() && !value.Any(char.IsControl);
}
