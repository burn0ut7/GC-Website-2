using Npgsql;

namespace GC.Infrastructure;

public static class SessionDeletion
{
    internal static async Task<bool> LockAndCheck(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid server, Guid mission, CancellationToken token)
    {
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1,0))", connection, transaction);
        gate.Parameters.AddWithValue($"mission:{server}:{mission}");
        await gate.ExecuteNonQueryAsync(token);
        await using var check = new NpgsqlCommand("SELECT EXISTS (SELECT FROM gc.deleted_sessions WHERE server_id=$1 AND mission_id=$2)", connection, transaction);
        check.Parameters.AddWithValue(server);
        check.Parameters.AddWithValue(mission);
        return (bool)(await check.ExecuteScalarAsync(token))!;
    }

    public static async Task<bool> Remove(NpgsqlDataSource db, Guid server, Guid mission, Guid user, CancellationToken token)
    {
        await using var connection = await db.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await LockAndCheck(connection, transaction, server, mission, token)) return true;
        await using var mark = new NpgsqlCommand("""
            INSERT INTO gc.deleted_sessions(server_id,mission_id,deleted_by)
            SELECT $1,$2,$3 WHERE EXISTS (SELECT FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2)
                OR EXISTS (SELECT FROM gc.telemetry_batches WHERE server_id=$1 AND mission_id=$2)
            """, connection, transaction);
        mark.Parameters.AddWithValue(server);
        mark.Parameters.AddWithValue(mission);
        mark.Parameters.AddWithValue(user);
        if (await mark.ExecuteNonQueryAsync(token) == 0) return false;
        foreach (var table in new[] {"session_edits", "session_events", "mission_players", "mission_batches", "telemetry_batches"})
        {
            await using var remove = new NpgsqlCommand($"DELETE FROM gc.{table} WHERE server_id=$1 AND mission_id=$2", connection, transaction);
            remove.Parameters.AddWithValue(server);
            remove.Parameters.AddWithValue(mission);
            await remove.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return true;
    }
}
