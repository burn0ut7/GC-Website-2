using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// Only the interactive viewer negotiates grouped reads. Keep single-revision
// readers (including automatic video rendering) on the original export path.
public static class PlaybackBatchReader
{
    public const int MaximumCount = 6;

    // A null result asks the viewer to split a large request. Return no rows
    // until every projected revision in this range has been verified.
    public static async Task<JsonElement[]?> Read(NpgsqlDataSource db, string archive, Guid server, Guid recording,
        int revision, int count, CancellationToken ct)
    {
        if (revision < 0 || count is < 1 or > MaximumCount || revision > int.MaxValue - (count - 1))
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 1) return [await Recordings.ExportBatch(db, archive, server, recording, revision, ct)];

        var files = new List<(string Name, int Bytes, string Hash, int Records)>(count);
        await using (var query = db.CreateCommand("""
            SELECT r.archive_name,r.byte_count,r.sha256,b.record_count
            FROM gc.telemetry_batches b JOIN gc.ingest_receipts r USING(server_id,recording_id,revision)
            WHERE r.stream='telemetry' AND b.server_id=$1 AND b.recording_id=$2 AND b.revision BETWEEN $3 AND $4
            ORDER BY b.revision
            """))
        {
            query.Parameters.AddWithValue(server);
            query.Parameters.AddWithValue(recording);
            query.Parameters.AddWithValue(revision);
            query.Parameters.AddWithValue(revision + (count - 1));
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                files.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3)));
        }
        if (files.Count != count) throw new FileNotFoundException("Missing replay batch.");
        if (files.Sum(f => (long)f.Bytes) > Intake.MaximumBytes || files.Sum(f => (long)f.Records) > 4096)
            return null;

        var result = new JsonElement[count];
        for (var i = 0; i < count; i++)
        {
            var file = files[i];
            using var batch = TelemetryBatch.Read(await TelemetryProjection.ReadVerified(archive, file.Name, file.Bytes, file.Hash, ct));
            result[i] = batch.RootElement.GetProperty("records").Clone();
        }
        return result;
    }
}
