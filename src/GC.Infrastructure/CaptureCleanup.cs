using System.Security.Cryptography;
using Npgsql;

namespace GC.Infrastructure;

public static class CaptureCleanup
{
    public static async Task<int> Run(NpgsqlDataSource database, string profile, string archive,
        Guid? expectedServer, string manifest, CancellationToken token)
    {
        var backup = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifest))!, "archive");
        if (!Path.IsPathFullyQualified(profile) || !Path.IsPathFullyQualified(archive) ||
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive)), backup, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Independent archive and backup directories are required.");
        string identity = Path.Combine(profile, "Lobby2History", "server-id.txt");
        if (!File.Exists(identity)) return 0;
        foreach (var path in new[]{profile,Path.GetDirectoryName(identity)!,identity,archive,backup,manifest})
            RejectLinks(path);
        Guid server = Guid.Parse((await File.ReadAllTextAsync(identity,token)).Trim());
        if (server == Guid.Empty || (expectedServer.HasValue && server != expectedServer))
            throw new InvalidDataException("Unexpected capture server identity.");
        var lines = File.ReadLines(manifest);
        if (!manifest.EndsWith(".dump.manifest", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a completed backup manifest.");
        using var dump = File.OpenRead(manifest[..^9]);
        if (lines.First() != "dump-sha256 " + Convert.ToHexString(await SHA256.HashDataAsync(dump,token)))
            throw new InvalidDataException("Backup dump checksum mismatch.");
        var covered = lines.Where(line=>line.StartsWith($"projected {server:N}-", StringComparison.Ordinal))
            .Select(line=>line["projected ".Length..]).ToDictionary(name=>name[..name.LastIndexOf('-')],StringComparer.Ordinal);
        var removed = 0;
        foreach (var (stream,folder) in OutboxDelivery.Folders)
        {
            var directory = Path.Combine(profile,folder);
            if (!Directory.Exists(directory)) continue;
            RejectLinks(directory);
            var lockFile = Path.Combine(directory,".ingest.lock");
            if (File.Exists(lockFile)) RejectLinks(lockFile);
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                var stem = Path.GetFileNameWithoutExtension(path);
                if (Path.GetExtension(path) is not (".json" or ".l2t") || stem.Length < 38 ||
                    !Guid.TryParseExact(stem[..36],"D",out var id) ||
                    !int.TryParse(stem[(stem.LastIndexOf('-')+1)..],out var revision) ||
                    !covered.TryGetValue($"{server:N}-{stream}-{id:N}-{revision}",out var expected)) continue;
                FileStream ownership;
                try { ownership = new FileStream(lockFile,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None); }
                catch (IOException) { continue; }
                using var lease = ownership;
                if (File.Exists(path+".ready") || !File.Exists(path)) continue;
                RejectLinks(path);
                // Published batch names are immutable. Deny writes while validating and deleting the source.
                using var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Delete);
                if (file.Length == 0 || file.Length > LobbyBatch.MaximumBytes(stream)) continue;
                var bytes = new byte[(int)file.Length];
                await file.ReadExactlyAsync(bytes,token);
                LobbyBatch batch;
                try { batch = LobbyBatch.Read(bytes); }
                catch (Exception error) when (LobbyBatch.IsInvalid(error)) { continue; }
                using (batch)
                {
                    if (batch.Stream != stream || batch.FileName != Path.GetFileName(path)) continue;
                    var hash = Convert.ToHexString(SHA256.HashData(bytes));
                    var name = $"{server:N}-{stream}-{batch.Id:N}-{batch.Revision}-{hash}.batch";
                    if (name != expected) continue;
                    await using var check = database.CreateCommand("""
                        SELECT EXISTS(SELECT FROM gc.ingest_receipts WHERE server_id=$1 AND stream=$2 AND recording_id=$3
                          AND revision=$4 AND status='projected' AND archive_name=$5 AND sha256=$6)
                        """);
                    check.Parameters.AddWithValue(server); check.Parameters.AddWithValue(stream);
                    check.Parameters.AddWithValue(batch.Id); check.Parameters.AddWithValue(batch.Revision);
                    check.Parameters.AddWithValue(name); check.Parameters.AddWithValue(hash);
                    if (await check.ExecuteScalarAsync(token) is not true) continue;
                    foreach (var root in new[]{archive,backup})
                    {
                        var copy = Path.Combine(root,name);
                        RejectLinks(copy);
                        using var saved = File.OpenRead(copy);
                        if (saved.Length != bytes.Length || Convert.ToHexString(await SHA256.HashDataAsync(saved,token)) != hash)
                            throw new InvalidDataException("Archived capture checksum mismatch.");
                    }
                    if (!File.Exists(path+".ready")) { File.Delete(path); removed++; }
                }
            }
        }
        return removed;
    }

    internal static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Capture cleanup requires ordinary files and directories.");
    }
}
