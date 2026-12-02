using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public static class RecordingVoiceActivity
{
    private const int MaxBatches = 1000;
    private const long MaxArchiveBytes = 128L * 1024 * 1024;

    public static async Task<object?> Read(NpgsqlDataSource database, string archive, Guid server, Guid recording, CancellationToken token)
    {
        var chunks = new List<(string Name, string Hash, int Bytes)>();
        await using (var query = database.CreateCommand("""
            SELECT r.archive_name, r.sha256, r.byte_count
            FROM gc.telemetry_batches b JOIN gc.ingest_receipts r
              ON r.server_id=b.server_id AND r.recording_id=b.recording_id AND r.revision=b.revision AND r.stream='telemetry'
            WHERE b.server_id=$1 AND b.recording_id=$2
            ORDER BY b.revision LIMIT $3
            """))
        {
            query.Parameters.AddWithValue(server);
            query.Parameters.AddWithValue(recording);
            query.Parameters.AddWithValue(MaxBatches + 1);
            await using var reader = await query.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                chunks.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        }
        if (chunks.Count == 0) return null;

        var activity = new Activity();
        long bytes = 0;
        var scannedBatches = 0;
        foreach (var chunk in chunks.Take(MaxBatches))
        {
            if (bytes + chunk.Bytes > MaxArchiveBytes) break;
            using var batch = TelemetryBatch.Read(await TelemetryProjection.ReadVerified(archive, chunk.Name, chunk.Bytes, chunk.Hash, token));
            activity.AddBatch(batch.RootElement);
            bytes += chunk.Bytes;
            scannedBatches++;
        }
        return activity.Report(scannedBatches, scannedBatches == chunks.Count);
    }

    internal sealed class Activity
    {
        private readonly HashSet<string> playerEntities = new();
        private readonly SortedDictionary<int, Minute> minutes = new();
        private readonly Channel local = new();
        private readonly Channel radio = new();
        private double? fromMs, untilMs;
        private int records;

        internal void AddBatch(JsonElement batch)
        {
            fromMs ??= batch.GetProperty("fromMs").GetDouble();
            untilMs = batch.GetProperty("untilMs").GetDouble();
            foreach (var row in batch.GetProperty("records").EnumerateArray())
            {
                var time = row.GetProperty("timeMs").GetDouble() - fromMs.Value;
                var key = (int)(time / 60000);
                if (!minutes.TryGetValue(key, out var minute))
                    minutes.Add(key, minute = new());
                minute.Records++;
                records++;

                var type = row.GetProperty("type").GetString();
                var data = row.GetProperty("data");
                if (type is "spawn" or "ownership")
                {
                    var entity = data.GetProperty("entity").GetString()!;
                    if (data.TryGetProperty("playerIdentity", out var identity) && !string.IsNullOrEmpty(identity.GetString()))
                        playerEntities.Add(entity);
                    else
                        playerEntities.Remove(entity);
                }
                if (type is "death" or "despawn")
                    playerEntities.Remove(data.GetProperty("entity").GetString()!);
                if (type is not ("voice-start" or "voice-refresh" or "voice-stop")) continue;

                var isLocal = data.GetProperty("channel").GetString() == "local";
                var channel = isLocal ? local : radio;
                if (type == "voice-stop")
                {
                    channel.Stops++;
                    channel.LastStopMs = time;
                    continue;
                }
                if (isLocal) minute.LocalSignals++;
                else minute.RadioSignals++;
                if (type == "voice-start") channel.Starts++;
                else channel.Refreshes++;
                channel.FirstSignalMs ??= time;
                channel.LastSignalMs = time;
                if (!playerEntities.Contains(data.GetProperty("entity").GetString()!))
                    channel.SignalsWithoutPlayer++;
            }
        }

        internal object Report(int scannedBatches, bool completeScan) => new
        {
            completeScan, scannedBatches, scannedRecords = records, scannedDurationMs = untilMs - fromMs,
            local, radio,
            minutes = minutes.Select(item => new { minute = item.Key, item.Value.Records, item.Value.LocalSignals, item.Value.RadioSignals })
        };

        private sealed class Minute
        {
            public int Records { get; set; }
            public int LocalSignals { get; set; }
            public int RadioSignals { get; set; }
        }

        private sealed class Channel
        {
            public int Starts { get; set; }
            public int Refreshes { get; set; }
            public int Stops { get; set; }
            public int SignalsWithoutPlayer { get; set; }
            public double? FirstSignalMs { get; set; }
            public double? LastSignalMs { get; set; }
            public double? LastStopMs { get; set; }
        }
    }
}
