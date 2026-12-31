using GC.Web;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

internal static class PlaybackBatches
{
    public static async Task Check(NpgsqlDataSource db, string archive)
    {
        var server = Guid.NewGuid();
        var recording = Guid.NewGuid();
        var mission = Guid.NewGuid();
        // Deliberately receive out of order and leave a hole after revision 2.
        foreach (var revision in new[] { 2, 0, 4, 1, 5, 6 })
        {
            var time = 1000 + revision * 200;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new {
                kind = "telemetry", schemaVersion = 2, missionId = mission, recordingId = recording, revision,
                startedAt = 1700000000, world = "worlds/test.ent", gameVersion = "test", assetManifestId = "fixture",
                clock = "session-world-ms", coordinates = "enfusion-world-metres", sampleHz = 5,
                firstSequence = revision + 1, fromMs = time, untilMs = time, closed = false, stopReason = "",
                droppedRecords = 0, factions = Array.Empty<object>(), slots = Array.Empty<object>(),
                coverage = new { actors = "players-and-ai", map = "server-faction-snapshots-1s", pose = "inferred",
                    shots = true, impacts = false, damage = true, grenades = true, vehicles = true, gear = true },
                records = new[] { new { sequence = revision + 1, timeMs = time, type = "map-state",
                    data = new { faction = "", markersAvailable = true, drawingsAvailable = true,
                        markers = Array.Empty<object>(), shapes = Array.Empty<object>() } } }
            });
            // Each large JSON document is valid alone. The pair exceeds the group budget.
            if (revision >= 5) bytes = [.. bytes, .. Enumerable.Repeat((byte)' ', 600_000)];
            if (!await Intake.Receive(db, archive, server, "telemetry", recording, revision, bytes, default))
                throw new Exception("Replay fixture rejected.");
        }
        while (await TelemetryProjection.ProjectNext(db, archive, default)) { }
        Task<JsonElement[]?> Read(int revision, int count) =>
            PlaybackBatchReader.Read(db, archive, server, recording, revision, count, default);
        var group = await Read(0, 3);
        if (group?.Length != 3) throw new Exception("Missing grouped replay rows.");
        for (var i = 0; i < group.Length; i++)
        {
            var single = await Recordings.ExportBatch(db, archive, server, recording, i, default);
            if (group[i][0].GetProperty("sequence").GetInt32() != i + 1 || !JsonElement.DeepEquals(group[i], single))
                throw new Exception("Batch order changed.");
        }
        static async Task Expect<T>(Task task) where T : Exception
        {
            try { await task; }
            catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name}.");
        }
        await Expect<ArgumentOutOfRangeException>(Read(0, 0));
        await Expect<ArgumentOutOfRangeException>(Read(0, PlaybackBatchReader.MaximumCount + 1));
        await Expect<ArgumentOutOfRangeException>(Read(int.MaxValue, 2));
        await Expect<FileNotFoundException>(Read(2, 3));
        await Expect<FileNotFoundException>(PlaybackBatchReader.Read(db, archive, Guid.NewGuid(), recording, 0, 2, default));
        if (await Read(5, 2) is not null || await Read(5, 1) is null || await Read(6, 1) is null)
            throw new Exception("Expected the client to split an oversized group.");
        // Fail the whole group even if only its last revision is damaged.
        var file = Directory.GetFiles(archive, $"{server:N}-telemetry-{recording:N}-2-*.batch").Single();
        var changed = await File.ReadAllBytesAsync(file);
        changed[0] ^= 1;
        await File.WriteAllBytesAsync(file, changed);
        await Expect<InvalidDataException>(Read(0, 3));
        Console.WriteLine("Passed ordered replay reads, manifest holes, size and integrity checks.");
    }
}
