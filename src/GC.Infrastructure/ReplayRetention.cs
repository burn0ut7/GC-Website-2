using System.Security.Cryptography;
using Npgsql;

namespace GC.Infrastructure;

public static class ReplayRetention
{
    private sealed record Batch(Guid Server, Guid Recording, int Revision, string Hash, bool Reimported);

    public static async Task<(long Retired, int Cleared, int Deferred)> Run(NpgsqlDataSource database,
        string archive, string? profile, Guid? expectedServer, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(archive) || !Directory.Exists(archive))
            throw new InvalidDataException("Expected the active capture archive.");
        CaptureCleanup.RejectLinks(archive);
        var local = profile == null ? null : await OutboxDelivery.ProfileServer(profile, expectedServer, token);
        if (profile != null && local == null) throw new InvalidDataException("Capture profile identity unavailable.");
        await using var expire = database.CreateCommand("SELECT gc.expire_replays()");
        var retired = (long)(await expire.ExecuteScalarAsync(token))!;
        // Claim a bounded amount of work. Interrupted or locked files become eligible again.
        await using var claim = database.CreateCommand("""
            WITH due AS (
                SELECT server_id,recording_id,revision FROM gc.expired_replay_files
                WHERE remove_after <= now() ORDER BY remove_after LIMIT 8192 FOR UPDATE SKIP LOCKED
            )
            UPDATE gc.expired_replay_files f SET remove_after=now()+interval '1 hour'
            FROM due d WHERE (f.server_id,f.recording_id,f.revision)=(d.server_id,d.recording_id,d.revision)
            RETURNING f.server_id,f.recording_id,f.revision,f.sha256,
                EXISTS (SELECT FROM gc.ingest_receipts r WHERE r.stream='telemetry'
                    AND (r.server_id,r.recording_id,r.revision,r.sha256) =
                        (f.server_id,f.recording_id,f.revision,f.sha256))
            """);
        var files = new List<Batch>();
        await using (var rows = await claim.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                files.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetInt32(2), rows.GetString(3), rows.GetBoolean(4)));

        var cleared = new List<Batch>();
        foreach (var batch in files)
        {
            token.ThrowIfCancellationRequested();
            if (batch.Reimported)
            {
                cleared.Add(batch);
                continue;
            }
            try
            {
                if (local == batch.Server)
                {
                    var directory = Path.Combine(profile!, OutboxDelivery.Folders["telemetry"]);
                    if (Directory.Exists(directory))
                    {
                        CaptureCleanup.RejectLinks(directory);
                        var stem = Path.Combine(directory, $"{batch.Recording:D}-telemetry-{batch.Revision}");
                        foreach (var path in new[] { stem + ".l2t", stem + ".json" })
                        {
                            if (File.Exists(path + ".ready")) throw new IOException("Delivery pending.");
                            await RemoveVerified(path, batch.Hash, token);
                        }
                    }
                }
                var name = $"{batch.Server:N}-telemetry-{batch.Recording:N}-{batch.Revision}-{batch.Hash}.batch";
                await RemoveVerified(Path.Combine(archive, name), batch.Hash, token);
                cleared.Add(batch);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Keep this receipt queued. An unreadable file must not stop other recordings.
            }
        }
        if (cleared.Count > 0)
        {
            await using var finish = database.CreateCommand("""
                DELETE FROM gc.expired_replay_files f USING unnest($1::uuid[],$2::uuid[],$3::int[]) AS done(s,r,v)
                WHERE (f.server_id,f.recording_id,f.revision)=(done.s,done.r,done.v)
                """);
            finish.Parameters.AddWithValue(cleared.Select(b => b.Server).ToArray());
            finish.Parameters.AddWithValue(cleared.Select(b => b.Recording).ToArray());
            finish.Parameters.AddWithValue(cleared.Select(b => b.Revision).ToArray());
            await finish.ExecuteNonQueryAsync(token);
        }
        return (retired, cleared.Count, files.Count - cleared.Count);
    }

    private static async Task RemoveVerified(string path, string hash, CancellationToken token)
    {
        try
        {
            CaptureCleanup.RejectLinks(path);
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            if (file.Length > LobbyBatch.MaximumBytes("telemetry") ||
                Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != hash)
                throw new InvalidDataException("Replay checksum mismatch.");
            File.Delete(path);
        }
        catch (FileNotFoundException) { } // Already reconciled by a backup or a previous attempt.
    }
}
