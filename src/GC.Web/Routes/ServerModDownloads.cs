using System.Buffers;
using System.Globalization;
using System.IO.Compression;

namespace GC.Web;

internal static class ServerModDownloads
{
    private const string Route = "/server-mods";
    private const int CopyBufferSize = 256 * 1024;

    internal static ServerModCatalog CreateCatalog(IConfiguration configuration, ILogger logger) =>
        new(configuration["ServerMods:ProfileDirectory"] ?? @"C:\Users\Administrator\Documents\My Games\ArmaReforger", logger);

    internal static void Map(WebApplication app, Action<RouteGroupBuilder,ServerModBandwidth>? extraRoutes=null)
    {
        var catalog = app.Services.GetService<ServerModCatalog>() ?? CreateCatalog(app.Configuration, app.Logger);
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
        extraRoutes?.Invoke(group,bandwidth);
        group.MapGet("", () => Results.File(Path.Combine(AppContext.BaseDirectory, "Pages", "server-mods.html"), "text/html"));
        group.MapGet("/catalog", () => bandwidth.Metadata(() => catalog.List() is {} mods
            ? Results.Ok(new { bandwidth.DownloadMbps, mods }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)));
        var scripts = Path.Combine(AppContext.BaseDirectory, "scripts");
        var updater = Path.Combine(scripts, "GC-Mod-Updater.ps1");
        var windows = new Lazy<byte[]>(() => System.Text.Encoding.UTF8.GetBytes(
            (File.ReadAllText(Path.Combine(scripts, "GC-Mod-Launcher.cmd")).TrimEnd() + "\n" +
             File.ReadAllText(updater)).ReplaceLineEndings("\r\n")));
        group.MapGet("/updater.cmd", () => bandwidth.Limit(() => Results.File(
            windows.Value, "application/octet-stream", "GC-Mod-Updater.cmd")));
        group.MapGet("/updater", () => bandwidth.Limit(() => Results.File(
            updater,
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
                    await Copy(file, target, 0, file.Size, ct);
                }
                if (catalog.Find(key) is null) http.Abort();
            }, "application/zip", mod.Folder + ".zip");
        }));

        // Offsets address the concatenated catalog files, including rewritten metadata.
        // A length requests a bounded segment. Existing offset-only clients get the tail.
        group.MapGet("/install/{key}", (string key, HttpContext http) =>
        {
            var query = http.Request.Query;
            var length = 0L;
            var bounded = query.TryGetValue("length", out var count);
            var validLength = bounded && ParseBytes(count.ToString(), out length) && length > 0;
            // Only short, explicitly bounded transfers qualify for extra slots.
            return length is >= (4 << 20) and <= (64 << 20) && validLength
                ? bandwidth.Slice(Download) : bandwidth.Limit(Download);

            IResult Download()
            {
                var offset = 0L;
                if (query.TryGetValue("offset", out var start) && !ParseBytes(start.ToString(), out offset))
                    return Results.BadRequest();
                if (bounded && !validLength) return Results.BadRequest();
                if (catalog.Find(key) is not {} mod) return Results.NotFound();
                var total = mod.Files.Sum(file => file.Size);
                if (offset >= total || length > total - offset) return Results.BadRequest();
                if (!bounded) length = total - offset;
                return Results.Stream(async output =>
                {
                    if (bounded)
                    {
                        http.Response.StatusCode = StatusCodes.Status206PartialContent;
                        http.Response.Headers.ContentRange = FormattableString.Invariant($"bytes {offset}-{offset + length - 1}/{total}");
                    }
                    http.Response.ContentLength = length;
                    var skip = offset;
                    var remaining = length;
                    foreach (var file in mod.Files)
                    {
                        if (skip >= file.Size) { skip -= file.Size; continue; }
                        var take = Math.Min(remaining, file.Size - skip);
                        await Copy(file, output, skip, take, http.RequestAborted, take == remaining ? Verify : null);
                        remaining -= take;
                        if (remaining == 0) break;
                        skip = 0;
                    }

                    // A range may end inside a multi-GB file. Revalidate the key before
                    // releasing the last bytes, even when the response spans only one file.
                    void Verify()
                    {
                        if (catalog.Find(key) is not null) return;
                        http.Abort();
                        throw new IOException("Server addon changed during download.");
                    }
                }, "application/octet-stream");
            }
        });
    }

    private static bool ParseBytes(string value, out long bytes) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out bytes) && !value.Contains('\0');

    private static async Task Copy(ServerModCatalog.Part part, Stream output, long skip, long count,
        CancellationToken ct, Action? verify = null)
    {
        if (part.Content is {} data)
        {
            verify?.Invoke();
            await output.WriteAsync(data.AsMemory((int)skip, (int)count), ct);
            return;
        }

        // Don't lock Workshop files against updates while a slow client is connected.
        var path = part.Source.FullName;
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(part.Source.DirectoryName!).HasFlag(FileAttributes.ReparsePoint)
            || File.GetLastWriteTimeUtc(path) != part.Source.LastWriteTimeUtc)
            throw new IOException("Server addon changed during download.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != part.Size) throw new IOException("Server addon size changed.");
        input.Position = skip;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            while (count > 0)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, CopyBufferSize)), ct);
                if (read == 0) throw new IOException("Incomplete server addon.");
                count -= read;
                if (count == 0) verify?.Invoke();
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
