using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace GC.Web;

internal static class ServerModDownloads
{
    private const string Route = "/server-mods";
    private static readonly EnumerationOptions Entries = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    private sealed record Item(string Name, string Version, string Key, bool Folder, FileInfo[] Files, string Parent);

    internal static void Map(WebApplication app)
    {
        var profile = app.Configuration["ServerMods:ProfileDirectory"] ?? @"C:\Users\Administrator\Documents\My Games\ArmaReforger";
        var roots = new[] { "addons", "mods" }.Select(name => Path.Combine(profile, name)).ToArray();
        app.MapGet(Route, (HttpContext http) =>
        {
            Headers(http);
            var rows = new StringBuilder();
            var available = false;
            foreach (var root in roots)
            {
                var entries = ListRoot(root, out var exists);
                foreach (var entry in entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var item = Describe(entry);
                    var size = item.Files.Sum(file => file.Length);
                    rows.Append($"<li><div><strong>{WebUtility.HtmlEncode(item.Name)}</strong><small>{WebUtility.HtmlEncode(item.Version)} · {size / 1048576d:N1} MiB</small></div><a href='{Route}/{Array.IndexOf(roots,root)}/{item.Key}'>Download{(item.Folder ? " ZIP" : "")}</a></li>");
                }
                available |= exists;
            }
            var status = available ? 200 : 503;
            var content = rows.Length > 0 ? $"<ul>{rows}</ul>" : available ? "<p>No mods installed.</p>" : "<p>The server mod folders are unavailable.</p>";
            return Results.Content($$"""
                <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
                <title>Server mod downloads · Global Conflicts</title><link rel="stylesheet" href="/site.css">
                <style>body{margin:0;color:#eee;font:1rem 'DM Sans',sans-serif}main{max-width:56rem;margin:auto;padding:2rem 1rem}ul{padding:0}li{display:flex;align-items:center;justify-content:space-between;gap:1rem;padding:.8rem 0;border-top:1px solid #56604f}strong{overflow-wrap:anywhere}small{display:block;color:#bac4b6}a{color:#d9e9b4;white-space:nowrap}</style>
                </head><body><main><p>Global Conflicts / Arma Reforger</p><h1>Server mod downloads</h1>
                <p>For a ZIP download, close the game and extract the mod folder into your Arma Reforger addons folder.</p>{{content}}</main></body></html>
                """, "text/html", statusCode: status);
        });
        app.MapGet(Route + "/{source:int}/{key}", (int source, string key, HttpContext http) =>
        {
            Headers(http);
            if (source < 0 || source >= roots.Length || key.Length != 64) return Results.NotFound();
            var root = roots[source];
            // Match the name digest first so a download only inspects its own files.
            foreach (var entry in ListRoot(root, out _))
            {
                if (!key.StartsWith(Digest(entry.Name), StringComparison.Ordinal)) continue;
                var item = Describe(entry);
                if (item.Key != key) break;
                if (!item.Folder) return Results.File(entry.FullName, "application/octet-stream", entry.Name, enableRangeProcessing: true);
                return Results.Stream(async output =>
                {
                    var ct = http.RequestAborted;
                    // ZipArchive writes small entry descriptors synchronously even with async file copies.
                    if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>() is {} body)
                        body.AllowSynchronousIO = true;
                    await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null, ct);
                    if (item.Files.Length == 0) zip.CreateEntry(item.Name + "/");
                    foreach (var file in item.Files)
                    {
                        var path = Path.GetRelativePath(item.Parent, file.FullName).Replace('\\', '/');
                        await zip.CreateEntryFromFileAsync(file.FullName, path, CompressionLevel.NoCompression, ct);
                    }
                    if (Describe(entry).Key != key) http.Abort();
                }, "application/zip", item.Name + ".zip");
            }
            return Results.NotFound();
        });
    }

    private static void Headers(HttpContext http)
    {
        http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        http.Response.Headers.CacheControl = "no-store";
    }

    private static FileSystemInfo[] ListRoot(string path, out bool exists)
    {
        var root = new DirectoryInfo(path);
        exists = root.Exists && !root.Attributes.HasFlag(FileAttributes.ReparsePoint);
        return exists ? root.GetFileSystemInfos("*", Entries) : [];
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    private static Item Describe(FileSystemInfo entry)
    {
        var folder = entry as DirectoryInfo;
        var parent = Path.GetDirectoryName(entry.FullName)!;
        FileInfo[] files = folder is null ? [(FileInfo)entry] : folder.GetFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        }).OrderBy(file => file.FullName, StringComparer.Ordinal).ToArray();
        var stamp = new StringBuilder();
        foreach (var file in files)
            stamp.Append(file.FullName).Append('\0').Append(file.Length).Append('\0').Append(file.LastWriteTimeUtc.Ticks).Append('\0');
        const string prefix = "addon.gproj_";
        const string suffix = "_manifest.json";
        var manifest = files.Select(file => file.Name).FirstOrDefault(name => name.StartsWith(prefix) && name.EndsWith(suffix) && name.Length > prefix.Length + suffix.Length);
        return new(entry.Name, manifest is null ? "Server copy" : manifest[prefix.Length..^suffix.Length],
            Digest(entry.Name) + Digest(stamp.ToString()), folder is not null, files, parent);
    }
}
