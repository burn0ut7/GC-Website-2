using System.Text;
using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class Recordings
{
    public const int MaximumPlaybackBatches = 6;

    public static async Task<JsonElement> ExportBatch(NpgsqlDataSource db,string archive,Guid server,Guid recording,int revision,CancellationToken ct)
        => (await ExportBatches(db,archive,server,recording,revision,1,ct))![0];

    // Adjacent, projected revisions only. A null result asks the viewer to split
    // a large request. Read and verify every file before emitting any events.
    public static async Task<JsonElement[]?> ExportBatches(NpgsqlDataSource db, string archive, Guid server, Guid recording,
        int revision, int count, CancellationToken ct)
    {
        if (revision < 0 || count is < 1 or > MaximumPlaybackBatches || revision > int.MaxValue - (count - 1))
            throw new ArgumentOutOfRangeException(nameof(count));
        var files = new List<(string Name,int Bytes,string Hash,int Records)>(count);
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
                files.Add((reader.GetString(0),reader.GetInt32(1),reader.GetString(2),reader.GetInt32(3)));
        }
        if (files.Count != count) throw new FileNotFoundException("Missing replay batch.");
        if (count > 1 && (files.Sum(f => (long)f.Bytes) > Intake.MaximumBytes || files.Sum(f => (long)f.Records) > 4096))
            return null;
        var result = new JsonElement[count];
        for (var i = 0; i < count; i++)
        {
            var file = files[i];
            using var batch = TelemetryBatch.Read(await TelemetryProjection.ReadVerified(archive,file.Name,file.Bytes,file.Hash,ct));
            result[i] = batch.RootElement.GetProperty("records").Clone();
        }
        return result;
    }

    public static async Task<object?> Summary(NpgsqlDataSource database, Guid server, Guid recording, CancellationToken token, bool includeRevisions=false)
    {
        await using var connection = await database.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var recent = false;
        var receipts = new Dictionary<string, long>();
        await using (var query = new NpgsqlCommand("SELECT status,count(*),max(received_at)>now()-interval '30 minutes' FROM gc.ingest_receipts WHERE server_id=$1 AND recording_id=$2 AND stream='telemetry' GROUP BY status", connection, transaction))
        {
            query.Parameters.AddWithValue(server); query.Parameters.AddWithValue(recording);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                receipts.Add(reader.GetString(0), reader.GetInt64(1));
                recent |= reader.GetBoolean(2);
            }
        }
        if (receipts.Count == 0) return null;
        int[]? revisions = null;
        var count = 0L; var allPresent = false; var closed = false; var drops = 0;
        long missingBatches = 0, sequenceBreaks = 0;
        double? from = null, until = null; long records = 0;
        await using (var query = new NpgsqlCommand("""
            SELECT count(*), min(revision), max(revision), min(from_ms), max(until_ms),
                coalesce(sum(record_count),0), bool_or(closed), coalesce(max(dropped_records),0),
                count(*) FILTER (WHERE first_sequence <> expected),
                count(*) FILTER (WHERE closed)=1 AND max(revision) FILTER (WHERE closed)=max(revision)
            FROM (
                SELECT revision,from_ms,until_ms,record_count,closed,dropped_records,first_sequence,
                    lag(first_sequence::bigint+record_count,1,1) OVER (ORDER BY revision) AS expected
                FROM gc.telemetry_batches WHERE server_id=$1 AND recording_id=$2
            ) ordered
            """, connection, transaction))
        {
            query.Parameters.AddWithValue(server); query.Parameters.AddWithValue(recording);
            await using var reader = await query.ExecuteReaderAsync(token); await reader.ReadAsync(token);
            count = reader.GetInt64(0);
            if (count > 0)
            {
                from = reader.GetDouble(3); until = reader.GetDouble(4); records = reader.GetInt64(5);
                closed = reader.GetBoolean(6); drops = reader.GetInt32(7);
                missingBatches = (long)reader.GetInt32(2) + 1 - count;
                sequenceBreaks = reader.GetInt64(8);
                allPresent = closed && reader.GetBoolean(9) && missingBatches == 0;
            }
        }
        if(includeRevisions)
        {
            await using var revisionsQuery=new NpgsqlCommand("SELECT ARRAY(SELECT revision FROM gc.telemetry_batches WHERE server_id=$1 AND recording_id=$2 ORDER BY revision)",connection,transaction);
            revisionsQuery.Parameters.AddWithValue(server); revisionsQuery.Parameters.AddWithValue(recording);
            revisions=(int[]?)await revisionsQuery.ExecuteScalarAsync(token);
        }
        // Archived receipts survive session removal. A projected receipt with no remaining
        // batches represents a removed recording, even after a later delivery is rejected.
        if (count == 0 && receipts.ContainsKey("projected")) return null;
        JsonElement? metadata = null;
        await using (var query = new NpgsqlCommand("SELECT header FROM gc.telemetry_batches WHERE server_id=$1 AND recording_id=$2 ORDER BY revision LIMIT 1", connection, transaction))
        {
            query.Parameters.AddWithValue(server); query.Parameters.AddWithValue(recording);
            if (await query.ExecuteScalarAsync(token) is string header)
            {
                using var doc = JsonDocument.Parse(header);
                metadata = doc.RootElement.Clone();
            }
        }
        var playerNames = new Dictionary<string, string>();
        if (includeRevisions && metadata is JsonElement headerData &&
            headerData.TryGetProperty("missionId", out var missionId) && missionId.TryGetGuid(out var mission))
        {
            await using var names = new NpgsqlCommand("""
                SELECT DISTINCT ON (identity) identity,name FROM (
                    SELECT identity,name,1 priority,0 sequence FROM gc.mission_players WHERE server_id=$1 AND mission_id=$2
                    UNION ALL
                    SELECT p.identity,p.name,0,e.sequence FROM gc.session_events e
                    CROSS JOIN LATERAL (VALUES (e.actor,e.detail::jsonb->>'actorName'),
                                              (e.target,e.detail::jsonb->>'targetName')) p(identity,name)
                    WHERE server_id=$1 AND mission_id=$2 AND e.event_type<>'admin'
                ) names WHERE identity<>'' AND name<>'' AND identity<>name
                ORDER BY identity,priority DESC,sequence DESC
                """, connection, transaction);
            names.Parameters.AddWithValue(server); names.Parameters.AddWithValue(mission);
            await using var reader = await names.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) playerNames.Add(reader.GetString(0), reader.GetString(1));
        }
        var types = new Dictionary<string, long>();
        await using (var query = new NpgsqlCommand("""
            SELECT item.key, sum(item.value::bigint)::bigint FROM gc.telemetry_batches b
            CROSS JOIN LATERAL jsonb_each_text(b.type_counts) item
            WHERE server_id=$1 AND recording_id=$2 GROUP BY item.key
            """, connection, transaction))
        {
            query.Parameters.AddWithValue(server); query.Parameters.AddWithValue(recording);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) types.Add(reader.GetString(0), reader.GetInt64(1));
        }
        await using var entities = new NpgsqlCommand("""
            SELECT count(DISTINCT entity) FROM gc.telemetry_batches b CROSS JOIN LATERAL unnest(b.spawned_entities) entity
            WHERE server_id=$1 AND recording_id=$2
            """, connection, transaction);
        entities.Parameters.AddWithValue(server); entities.Parameters.AddWithValue(recording);
        var entityCount = (long)(await entities.ExecuteScalarAsync(token))!;
        var pending = receipts.GetValueOrDefault("received_unvalidated");
        var rejected = receipts.GetValueOrDefault("rejected") + receipts.GetValueOrDefault("failed");
        return new { recordingId = recording, allBatchesPresent = allPresent, closed, droppedRecords = drops, missingBatches, sequenceBreaks,
            status = pending > 0 ? (recent ? "pending" : "incomplete") : rejected > 0 || drops > 0 || sequenceBreaks > 0 || types.GetValueOrDefault("gap") > 0 ? "degraded" : allPresent ? "complete" : "incomplete",
            validatedBatches = count, revisions, receipts, fromMs = from, untilMs = until, durationMs = until - from,
            recordCount = records, spawnedEntityCount = entityCount, recordTypes = types, playerNames, metadata };
    }

    public static async Task<object> Range(NpgsqlDataSource database, string archive, Guid server, Guid recording,
        double from, double until, int afterSequence, int limit, CancellationToken token, string? type = null)
    {
        if (type?.Length > 64) throw new ArgumentException("Invalid event type.");
        if (!double.IsFinite(from) || !double.IsFinite(until) || from < 0 || until < from || until - from > 60000 || afterSequence < 0 || limit is < 1 or > 500)
            throw new ArgumentException("Range must be at most 60 seconds with 1..500 records.");
        var chunks = new List<(string Name, string Hash, int Bytes, int LastSequence)>();
        await using (var command = database.CreateCommand("""
            SELECT r.archive_name,r.sha256,r.byte_count,b.first_sequence+b.record_count-1
            FROM gc.telemetry_batches b JOIN gc.ingest_receipts r
              ON r.server_id=b.server_id AND r.recording_id=b.recording_id AND r.revision=b.revision AND r.stream='telemetry'
            WHERE b.server_id=$1 AND b.recording_id=$2 AND b.until_ms >= $3 AND b.from_ms <= $4
              AND b.first_sequence+b.record_count-1 > $5
            ORDER BY b.revision LIMIT 9
            """))
        {
            command.Parameters.AddWithValue(server); command.Parameters.AddWithValue(recording);
            command.Parameters.AddWithValue(from); command.Parameters.AddWithValue(until); command.Parameters.AddWithValue(afterSequence);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) chunks.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));
        }
        var records = new List<JsonElement>(); var responseBytes = 0; var scanned = 0; var cursor = afterSequence;
        foreach (var chunk in chunks.Take(8))
        {
            using var batch = TelemetryBatch.Read(await TelemetryProjection.ReadVerified(archive, chunk.Name, chunk.Bytes, chunk.Hash, token));
            scanned++;
            foreach (var record in batch.RootElement.GetProperty("records").EnumerateArray())
            {
                var sequence = record.GetProperty("sequence").GetInt32();
                if (sequence <= afterSequence) continue;
                var time = record.GetProperty("timeMs").GetDouble();
                if (time >= from && time <= until && (string.IsNullOrEmpty(type) || record.GetProperty("type").GetString() == type))
                {
                    var bytes = Encoding.UTF8.GetByteCount(record.GetRawText());
                    if (records.Count >= limit || responseBytes + bytes > 2 * 1024 * 1024)
                        return Result(cursor);
                    records.Add(record.Clone()); responseBytes += bytes;
                }
                cursor = sequence;
            }
            cursor = Math.Max(cursor, chunk.LastSequence);
        }
        return Result(chunks.Count > 8 ? cursor : null);

        object Result(int? next) => new { recordingId = recording, fromMs = from, untilMs = until,
            records, nextAfterSequence = next, scannedBatches = scanned,
            semantics = "Recorded events only; no interpolation, seek baseline or inferred continuity." };
    }
}
