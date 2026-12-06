using System.IO.Compression;

namespace GC.Web;

internal static class BackupDownload
{
    internal static string? DirectoryPath(IConfiguration config)
    {
        if (config["Storage:BackupDirectory"] is { Length: > 0 } path) return path;
        return Environment.GetEnvironmentVariable("ConnectionStrings__Gc") is null &&
            config["LocalPostgresRoot"] is { Length: > 0 } root ? Path.Combine(root, "backups") : null;
    }

    internal static IResult Download(HttpContext context, IConfiguration config)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var root = DirectoryPath(config);
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            return Results.Text("The backup directory is not configured.", statusCode: 503);

        var files = new List<(string Path, string Name)>();
        try
        {
            for (var parent = new DirectoryInfo(root); parent != null; parent = parent.Parent)
                CheckDirectory(parent);

            // Manifests publish last. An archive enumerated after the manifests includes
            // every immutable batch belonging to those snapshots, even during a new backup.
            AddFiles(root, "*.dump.manifest", "");
            AddFiles(root, "*.dump", "");
            if (files.Count == 0) return Results.Text("No database backups are available yet.", statusCode: 404);
            var archive = new DirectoryInfo(Path.Combine(root, "archive"));
            try { CheckDirectory(archive); AddFiles(archive.FullName, "*.batch", "archive/"); }
            catch (IOException ex) when ((ex is DirectoryNotFoundException or FileNotFoundException) &&
                !files.Any(f => f.Name.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase))) { }
        }
        catch (DirectoryNotFoundException) { return Results.Text("The backup directory or archive is unavailable.", statusCode: 503); }
        catch (IOException) { return Results.Text("The website could not read the backup files.", statusCode: 503); }
        catch (UnauthorizedAccessException) { return Results.Text("The website could not read the backup files.", statusCode: 503); }

        return Results.Stream(async _ =>
        {
            var ct = context.RequestAborted;
            // ZIP entry trailers can write synchronously. Buffer those writes over the response pipe.
            await using var output = new BufferedStream(context.Response.BodyWriter.AsStream(leaveOpen: true), 65536);
            await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null, ct);
            try
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (File.GetAttributes(file.Path).HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("Backup links are unsupported.");
                    await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var entry = zip.CreateEntry("backups/" + file.Name, CompressionLevel.Fastest);
                    await using var target = await entry.OpenAsync(ct);
                    await input.CopyToAsync(target, ct);
                }
            }
            catch { context.Abort(); throw; }
        }, "application/zip", $"gc-backups-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z.zip");

        void AddFiles(string directory, string pattern, string prefix)
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern))
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Backup links are unsupported.");
                files.Add((file, prefix + Path.GetFileName(file)));
            }
        }
    }

    private static void CheckDirectory(DirectoryInfo directory)
    {
        var attributes = File.GetAttributes(directory.FullName);
        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Expected a private backup directory.");
    }
}
