using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using GC.Web;

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

static void CheckScheduling()
{
    var order = new ServerModBandwidth.Schedule();
    var first = IPAddress.Parse("192.0.2.1");
    var second = IPAddress.Parse("192.0.2.2");
    var early = order.Join(first, 0);
    order.Enqueue(early, 64 * 1024);
    var later = order.Join(second, 1);
    for (var i = 0; i < 24; i++)
    {
        if (i > 0) Check(order.Join(second, i) == later, "All lanes share an address.");
        order.Enqueue(later, 128 * 1024);
    }
    // Simulate continuous demand with unequal write sizes, independently of the
    // OS timer or thread scheduling. Each late lane must also get at least one turn.
    var initial = later.Pending.ToHashSet();
    long firstBytes = 0, secondBytes = 0;
    for (var i = 0; i < 500; i++)
    {
        var peer = order.Next()!;
        var count = peer.Pending.First!.Value.Remaining;
        initial.Remove(order.Grant(peer, count));
        if (peer == early) firstBytes += count;
        else secondBytes += count;
        order.Enqueue(peer, count);
    }
    Check(firstBytes == 2 * secondBytes && secondBytes > 0 && initial.Count == 0,
        "One earlier stream must get twice the byte share of 24 later streams combined.");
    early.Pending.Clear();
    for (var i = 0; i < 50; i++)
    {
        Check(order.Next() == later, "An idle address must not reserve capacity.");
        order.Grant(later, 128 * 1024);
        order.Enqueue(later, 128 * 1024);
    }
    order.Leave(early, 100);
    Check(order.SegmentLimit == 24 && order.Join(first, 5099) == early, "Brief gaps retain priority without reserving capacity.");
    order.Enqueue(early, 64 * 1024);
    Check(early.Service >= later.Service - 256 * 1024, "An idle downloader must not bank a catch-up burst.");
    early.Pending.Clear();
    order.Leave(early, 5100);
    Check(order.Join(first, 10100).Order > later.Order, "Priority expires after five seconds without requests.");
}
CheckScheduling();

static void CheckCorePack()
{
    const string root = ServerModCatalog.WorkshopId, a = "AAAAAAAAAAAAAAAA", b = "BBBBBBBBBBBBBBBB";
    var dependencies = new Dictionary<string, string[]> {
        [root] = ["58D0FB3206B6F859", a.ToLowerInvariant(), ""],
        [a] = [b, "6566A2D70498DA6B"], [b] = [a]
    };
    string Read(string id) => $"GameProject {{\n GUID \"{id}\"\n Dependencies {{ " +
        string.Join(" ", dependencies[id].Select(dep => $"\"{dep}\"")) + " }\n}";
    Check(ServerModCatalog.ResolveCore(Read).SetEquals([root,a,b]), "Core must include nested dependencies once.");
    dependencies[root] = [b];
    dependencies[b] = [];
    Check(ServerModCatalog.ResolveCore(Read).SetEquals([root,b]), "Removed mods must leave the pack.");
    try { ServerModCatalog.ResolveCore(id => id == b ? "broken" : Read(id)); }
    catch (InvalidDataException) { return; }
    throw new Exception("An unreadable dependency should prevent a partial core list.");
}
CheckCorePack();

static async Task CheckActiveShares(IServiceProvider services)
{
    var limiter = new ServerModBandwidth(new ConfigurationManager());
    limiter.SetPlayers(0, TimeSpan.Zero);
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    var data = new byte[256 * 1024];
    long firstBytes = 0, total = 0;
    async Task StreamUntilStopped(bool early)
    {
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = stop.Token };
        context.Connection.RemoteIpAddress = IPAddress.Parse(early ? "192.0.2.1" : "192.0.2.2");
        context.Response.Body = new Sink(count =>
        {
            if (early) Interlocked.Add(ref firstBytes, count);
            if (Interlocked.Add(ref total, count) >= 64 * 1024 * 1024) stop.Cancel();
        });
        IResult Payload() => Results.Stream(async output =>
        {
            await start.Task;
            while (true) await output.WriteAsync(data, stop.Token);
        });
        try { await (early ? limiter.Limit(Payload) : limiter.Slice(Payload)).ExecuteAsync(context); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
    var first = StreamUntilStopped(true);
    var other = Enumerable.Range(0, 24).Select(_ => StreamUntilStopped(false)).ToArray();
    start.SetResult();
    await Task.WhenAll(other.Append(first));
    Console.WriteLine($"One older stream received {firstBytes * 100d / total:N1}% against 24 newer slices from another IP.");
    Check(total >= 64 * 1024 * 1024 && firstBytes > total / 2 && firstBytes < total * .8, "Both downloaders must progress with earlier priority.");
}

var settings = new ConfigurationManager();
var defaults = new ServerModBandwidth(settings);
Check(defaults.DownloadMbps == 500, "Start conservatively before the first sample.");
foreach (var players in new int?[] { 0, 9, 10, 100, -1, null })
{
    defaults.SetPlayers(1, TimeSpan.Zero);
    defaults.SetPlayers(players, TimeSpan.Zero);
    Check(defaults.DownloadMbps == (players is 0 or 9 ? 800 : 500), $"Unexpected limit for {players} players.");
}
foreach (var age in new[] { -1, 45, 60 })
{
    defaults.SetPlayers(0, TimeSpan.FromSeconds(age));
    Check(defaults.DownloadMbps == 500, "Invalid or stale data must select the busy rate.");
}
defaults.SetPlayers(0, TimeSpan.FromSeconds(44.8));
Check(defaults.DownloadMbps == 800, "A fresh zero-player sample should select the quiet rate.");
await Task.Delay(250);
Check(defaults.DownloadMbps == 500, "An unrefreshed sample must expire without another poll.");
foreach (var value in new string?[] { null, "0", "-1", "10001", "invalid" })
{
    settings["ServerMods:DownloadMbps"] = value;
    Check(new ServerModBandwidth(settings).DownloadMbps == 500, "An invalid rate must not disable the limit.");
}
settings["ServerMods:DownloadMbps"] = "4";
var bandwidth = new ServerModBandwidth(settings);
bandwidth.SetPlayers(0, TimeSpan.Zero);
Check(bandwidth.DownloadMbps == 4, "A single configured limit must stay fixed.");
settings["ServerMods:QuietDownloadMbps"] = "32";
var changing = new ServerModBandwidth(settings);
changing.SetPlayers(9, TimeSpan.Zero);
Check(changing.DownloadMbps == 32, "The configured quiet limit should apply.");
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Configuration["ServerMods:ProfileDirectory"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
var guard = new ServerModBandwidth(settings);
builder.Services.AddSingleton(guard);
await using var app = builder.Build();
var file = Path.GetTempFileName();
try
{
    var data = new byte[400_000];
    Random.Shared.NextBytes(data);
    await File.WriteAllBytesAsync(file, data);
    var transitionData = new byte[800_000];
    // Simulate distinct transport peers inside this loopback-only fixture.
    app.Use((http, next) =>
    {
        http.Connection.RemoteIpAddress = http.Request.Query["peer"].ToString() switch
        {
            "2" => IPAddress.Parse("192.0.2.2"),
            "3" => IPAddress.Parse("192.0.2.3"),
            _ => IPAddress.Parse("192.0.2.1")
        };
        return next(http);
    });
    ServerModDownloads.Map(app);
    app.MapGet("/transition", () => changing.Limit(() => Results.Stream(async output => await output.WriteAsync(transitionData))));
    app.MapGet("/file", () => bandwidth.Limit(() => Results.File(file, enableRangeProcessing: true)));
    app.MapGet("/slice", () => bandwidth.Slice(() => Results.Stream(output => output.WriteAsync(data).AsTask())));
    app.MapGet("/hold-slice", (HttpContext http) => defaults.Slice(() => Results.Stream(async output =>
    {
        await output.WriteAsync(data, http.RequestAborted);
        await Task.Delay(Timeout.Infinite, http.RequestAborted);
    })));
    app.MapGet("/zip", () => bandwidth.Limit(() => Results.Stream(async output =>
    {
        await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null);
        await zip.CreateEntryFromFileAsync(file, "mod/data.pak", CompressionLevel.NoCompression);
    }, "application/zip")));
    app.MapGet("/many", () => defaults.Limit(() => Results.Stream(async output =>
    {
        await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, true, null);
        for (var i = 0; i < 16; i++)
        {
            for (var j = 0; j < 20; j++) zip.CreateEntry($"mod/{i}/metadata-{j}");
            await zip.CreateEntryFromFileAsync(file, $"mod/{i}/data.pak", CompressionLevel.NoCompression);
        }
    }, "application/zip")));
    app.MapGet("/hold", (HttpContext http) => bandwidth.Limit(() => Results.Stream(async output =>
    {
        await output.WriteAsync(data, http.RequestAborted);
        await Task.Delay(Timeout.Infinite, http.RequestAborted);
    })));
    await app.StartAsync();
    using var client = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 })
        { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(12) };
    async Task CheckBudget(bool download, int perAddress, int aggregate)
    {
        var calls = 0;
        IResult Factory() { calls++; return Results.NoContent(); }
        var result = download ? guard.Limit(Factory) : guard.Metadata(Factory);
        async Task<int> Attempt(IPAddress address)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            context.Connection.RemoteIpAddress = address;
            context.Request.Headers["X-Forwarded-For"] = "192.0.2.99";
            await result.ExecuteAsync(context);
            return context.Response.StatusCode;
        }
        for (var i = 0; i < aggregate; i++)
        {
            var address = IPAddress.Parse($"192.0.2.{1 + i / perAddress}");
            Check(await Attempt(address) == 204, "Requests within the budget must be admitted.");
            if (i == perAddress - 1)
                Check(await Attempt(address.MapToIPv6()) == 429, "Mapped IPv4 addresses must share one budget.");
        }
        Check(await Attempt(IPAddress.IPv6Loopback) == 429 && calls == aggregate,
            "Rejection must precede any filesystem or catalog work.");
    }
    await CheckBudget(true, 384, 1152);
    await CheckBudget(false, 12, 64);
    var reset = Task.Delay(10_050);
    await CheckActiveShares(app.Services);
    foreach (var path in new[] { "/catalog", "/0/invalid", "/install/invalid?offset=bad", "/install/invalid?length=8388608", "/updater" })
    {
        using var denied = await client.GetAsync("/server-mods" + path);
        Check((int)denied.StatusCode == 429 && denied.Headers.RetryAfter?.Delta > TimeSpan.Zero,
            "Expected the admission guard on " + path);
    }
    var clock = Stopwatch.StartNew();
    using var range = new HttpRequestMessage(HttpMethod.Get, "/file");
    range.Headers.Range = new RangeHeaderValue(100_000, 399_999);
    var raw = client.GetByteArrayAsync("/slice");
    var partial = client.SendAsync(range);
    var archive = client.GetByteArrayAsync("/zip");
    await Task.WhenAll(raw, partial, archive);
    var seconds = clock.Elapsed.TotalSeconds;
    Check((await raw).SequenceEqual(data), "Slice mismatch.");
    using var response = await partial;
    Check(response.StatusCode == HttpStatusCode.PartialContent &&
        (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(data.Skip(100_000)), "Range mismatch.");
    using var readZip = new ZipArchive(new MemoryStream(await archive));
    using var extracted = new MemoryStream();
    await readZip.Entries.Single().Open().CopyToAsync(extracted);
    Check(extracted.ToArray().SequenceEqual(data), "Incomplete archive.");
    var mbps = (data.Length + 300_000 + (await archive).Length) * 8 / seconds / 1_000_000;
    Check(mbps < 4.2 && mbps > 2, $"Expected a shared 4 Mbps cap, got {mbps:N2} Mbps.");

    foreach (var (players, limit) in new[] { (10, 500), (9, 800) })
    {
        defaults.SetPlayers(players, TimeSpan.Zero);
        clock.Restart();
        var sizes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            await using var body = await client.GetStreamAsync("/many?peer=" + (1 + i / 4));
            var buffer = new byte[64 * 1024];
            var total = 0;
            int count;
            while ((count = await body.ReadAsync(buffer)) != 0) total += count;
            Check(total > 16 * data.Length, "Missing ZIP content.");
            return total;
        }));
        var actual = sizes.Sum() * 8 / clock.Elapsed.TotalSeconds / 1_000_000;
        Check(actual > limit * .6 && actual < limit * 1.05, $"Expected a shared {limit} Mbps cap, got {actual:N2} Mbps.");
        Console.WriteLine($"Eight multi-entry ZIPs shared {actual:N2} Mbps with {players} players (cap {limit} Mbps).");
    }

    async Task<HttpResponseMessage[]> HoldSlices(int peer, int suggested)
    {
        var requests = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
            client.GetAsync("/hold-slice?peer=" + peer, HttpCompletionOption.ResponseHeadersRead)));
        Check(requests.All(r => r.IsSuccessStatusCode && r.Headers.GetValues("X-GC-Segment-Limit").Single() == suggested.ToString()),
            $"Expected 24 admitted slices and a {suggested}-connection suggestion for peer {peer}.");
        return requests;
    }
    var firstSlices = await HoldSlices(1, 24);
    using var overIp = await client.GetAsync("/hold-slice", HttpCompletionOption.ResponseHeadersRead);
    Check((int)overIp.StatusCode == 429, "A 25th slice from one address should wait.");
    var secondSlices = await HoldSlices(2, 18);
    using var overflow = await client.GetAsync("/hold-slice?peer=3", HttpCompletionOption.ResponseHeadersRead);
    Check((int)overflow.StatusCode == 429, "Too many slices across addresses.");
    foreach (var slice in firstSlices.Concat(secondSlices)) slice.Dispose();

    // Switch while a single large response write is in progress. A per-request
    // or per-write snapshot would send the entire 800 KB in about 200 ms.
    clock.Restart();
    await using (var body = await client.GetStreamAsync("/transition"))
    {
        var buffer = new byte[transitionData.Length];
        await body.ReadExactlyAsync(buffer.AsMemory(0, 256_000));
        Check(clock.Elapsed.TotalSeconds < .45, "The initial quiet rate did not apply.");
        changing.SetPlayers(10, TimeSpan.Zero);
        clock.Restart();
        await body.ReadExactlyAsync(buffer.AsMemory(256_000));
        Check(clock.Elapsed.TotalSeconds > .6, "An active response ignored the new busy limit.");
    }

    async Task<HttpResponseMessage[]> Hold(int peer) => await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
        client.GetAsync("/hold?peer=" + peer, HttpCompletionOption.ResponseHeadersRead)));
    var first = await Hold(1);
    using var extra = new HttpRequestMessage(HttpMethod.Get, "/file");
    extra.Headers.Add("X-Forwarded-For", "192.0.2.77");
    using var deniedExtra = await client.SendAsync(extra);
    Check((int)deniedExtra.StatusCode == 429, "A fifth transfer must wait despite a spoofed header.");
    var active = first.Concat(await Hold(2)).ToArray();
    Check(active.All(r => r.IsSuccessStatusCode), "Expected eight simultaneous transfers from two peers.");
    using var busy = await client.GetAsync("/file?peer=3");
    Check((int)busy.StatusCode == 429 && busy.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(5),
        "The ninth transfer should be asked to retry.");
    foreach (var held in active) held.Dispose();
    for (var attempt = 0; ; attempt++)
    {
        await Task.Delay(100);
        using var retry = await client.GetAsync("/file");
        if (retry.IsSuccessStatusCode) break;
        Check(attempt < 40, "Disconnects did not release transfer slots.");
    }
    await reset;
    using var recovered = await client.GetAsync("/server-mods/0/invalid");
    Check(recovered.StatusCode == HttpStatusCode.NotFound, "The request budget should reset after ten seconds.");
    Console.WriteLine($"ZIP + file + range shared {mbps:N2} Mbps. Verified 429, Retry-After and disconnect recovery.");
}
finally
{
    await app.StopAsync();
    File.Delete(file);
}

sealed class Sink(Action<int> receive) : MemoryStream
{
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        receive(buffer.Length);
        return ValueTask.CompletedTask;
    }
}
