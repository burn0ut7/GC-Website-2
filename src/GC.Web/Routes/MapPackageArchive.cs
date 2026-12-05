using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GC.Web;

internal static class MapPackageArchive
{
    private const string PortableName = "package.zip";
    private const string SharedName = "package-shared.zip";
    private static readonly Regex PreviewPath = new("^maps/buildings/[a-f0-9]{16}\\.webp$");
    private static readonly Regex Checksum = new("^[a-f0-9]{64}$");

    public static Dictionary<string, string> PreviewReferences(JsonArray files)
    {
        var previews = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var path = (string?)file!["path"] ?? "";
            if (!PreviewPath.IsMatch(path)) continue;
            var hash = ((string?)file["sha256"] ?? "").ToLowerInvariant();
            if (!Checksum.IsMatch(hash)) throw new InvalidDataException("Invalid preview checksum.");
            previews.Add(path, hash);
        }
        return previews;
    }

    public static async Task Retain(ZipArchive source, string original, string folder,
        IReadOnlyDictionary<string, string> previews, CancellationToken cancellation)
    {
        if (previews.Count == 0)
        {
            File.Copy(original, Path.Combine(folder, PortableName));
            return;
        }

        var path = Path.Combine(folder, SharedName);
        long previewBytes = 0;
        using (var reduced = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var entry in source.Entries)
            {
                if (previews.ContainsKey(entry.FullName))
                {
                    previewBytes += entry.Length + 512 + 2 * entry.FullName.Length;
                    continue;
                }
                await using var input = entry.Open();
                await CopyEntry(reduced, entry.FullName, input, cancellation);
            }
        }

        // Keep the original if rebuilding the portable archive could exceed the upload limit.
        if (new FileInfo(path).Length + previewBytes > MapPackages.UploadLimit)
        {
            File.Delete(path);
            File.Copy(original, Path.Combine(folder, PortableName));
        }
    }

    public static async Task<IResult> Download(string folder, string library, string id, CancellationToken cancellation)
    {
        var original = Path.Combine(folder, PortableName);
        if (File.Exists(original)) return Results.File(original, "application/zip", id + ".zip");

        var reduced = Path.Combine(folder, SharedName);
        if (!File.Exists(reduced)) return Results.NotFound();

        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "manifest.json"), cancellation));
        var previews = PreviewReferences(manifest!["files"]!.AsArray());
        var output = new FileStream(Path.Combine(Path.GetTempPath(), "gc-map-" + Guid.NewGuid().ToString("N") + ".zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            using (var source = ZipFile.OpenRead(reduced))
            using (var portable = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in source.Entries)
                {
                    await using var input = entry.Open();
                    await CopyEntry(portable, entry.FullName, input, cancellation);
                }
                foreach (var (path, hash) in previews)
                {
                    await using var input = File.OpenRead(Path.Combine(library, hash + ".webp"));
                    await CopyEntry(portable, path, input, cancellation);
                }
            }
            output.Position = 0;
            return Results.File(output, "application/zip", id + ".zip");
        }
        catch
        {
            await output.DisposeAsync();
            throw;
        }
    }

    private static async Task CopyEntry(ZipArchive destination, string path, Stream input, CancellationToken cancellation)
    {
        var compression = path.EndsWith(".json", StringComparison.Ordinal) ? CompressionLevel.Fastest : CompressionLevel.NoCompression;
        await using var output = destination.CreateEntry(path, compression).Open();
        await input.CopyToAsync(output, cancellation);
    }
}
