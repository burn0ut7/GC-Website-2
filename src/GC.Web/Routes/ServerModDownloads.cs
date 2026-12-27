using System.IO.Compression;

namespace GC.Web;

internal static class ServerModDownloads
{
    private const string Route = "/server-mods";

    internal static void Map(WebApplication app)
    {
        var profile = app.Configuration["ServerMods:ProfileDirectory"] ?? @"C:\Users\Administrator\Documents\My Games\ArmaReforger";
        var catalog = new ServerModCatalog(profile, app.Logger);
        var bandwidth = app.Services.GetRequiredService<ServerModBandwidth>();
        var group = app.MapGroup(Route).AddEndpointFilter(async (context, next) =>
        {
            var headers = context.HttpContext.Response.Headers;
            headers["X-Robots-Tag"] = "noindex, nofollow";
            headers.CacheControl = "no-store";
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Content-Security-Policy"] = "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
            return await next(context);
        });
        group.MapGet("", () => Results.File(Path.Combine(AppContext.BaseDirectory, "Pages", "server-mods.html"), "text/html"));
        group.MapGet("/catalog", () => bandwidth.Metadata(() => catalog.List() is {} mods
            ? Results.Ok(new { bandwidth.DownloadMbps, mods }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)));
        group.MapGet("/updater", () => bandwidth.Limit(() => Results.File(
            Path.Combine(AppContext.BaseDirectory, "scripts", "GC-Mod-Updater.ps1"),
            "application/octet-stream", "GC-Mod-Updater.ps1")));

        group.MapGet("/0/{key}", (string key, HttpContext http) => bandwidth.Limit(() =>
        {
            if (catalog.Find(key) is not {} mod) return Results.NotFound();
            return Results.Stream(async output =>
            {
                var ct = http.RequestAborted;
                await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null, ct);
                foreach (var file in mod.Files)
                {
                    var entry = zip.CreateEntry($"{mod.Folder}/{file.Name}", CompressionLevel.NoCompression);
                    await using var target = await entry.OpenAsync(ct);
                    await Copy(file, target, 0, ct);
                }
                if (catalog.Find(key) is null) http.Abort();
            }, "application/zip", mod.Folder + ".zip");
        }));

        // One request per addon. The catalog gives exact file boundaries, so neither side
        // needs to stage a multi-GB archive. Reconnects can continue at the last byte written.
        group.MapGet("/install/{key}", (string key, HttpContext http) => bandwidth.Limit(() =>
        {
            var skip = 0L;
            if (http.Request.Query.TryGetValue("offset", out var offset) &&
                !long.TryParse(offset.ToString(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out skip)) return Results.BadRequest();
            if (catalog.Find(key) is not {} mod) return Results.NotFound();
            var total = mod.Files.Sum(file => file.Size);
            if (skip >= total) return Results.BadRequest();
            return Results.Stream(async output =>
            {
                http.Response.ContentLength = total - skip;
                foreach (var file in mod.Files)
                {
                    if (skip >= file.Size) { skip -= file.Size; continue; }
                    if (file == mod.Files[^1] && catalog.Find(key) is null)
                    {
                        http.Abort();
                        return;
                    }
                    await Copy(file, output, skip, http.RequestAborted);
                    skip = 0;
                }
            }, "application/octet-stream");
        }));
    }

    private static async Task Copy(ServerModCatalog.Part part, Stream output, long skip, CancellationToken ct)
    {
        if (part.Content is {} data)
        {
            await output.WriteAsync(data.AsMemory((int)skip), ct);
            return;
        }

        // Don't lock Workshop files against updates while a slow client is connected.
        var path = part.Source.FullName;
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(part.Source.DirectoryName!).HasFlag(FileAttributes.ReparsePoint)
            || File.GetLastWriteTimeUtc(path) != part.Source.LastWriteTimeUtc)
            throw new IOException("Server addon changed during download.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != part.Size) throw new IOException("Server addon size changed.");
        input.Position = skip;
        await input.CopyToAsync(output, 64 * 1024, ct);
        if (input.Position != part.Size) throw new IOException("Incomplete server addon.");
    }
}
