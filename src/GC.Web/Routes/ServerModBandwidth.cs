using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http.Features;

namespace GC.Web;

// One instance per site, shared by ZIP, individual file and range responses.
internal sealed class ServerModBandwidth
{
    private sealed class Attempts { public int Downloads; public int Metadata; }
    private readonly Dictionary<IPAddress, Attempts> attempts = new();
    private sealed class Slots(int perIp, int capacity)
    {
        private readonly Dictionary<IPAddress, int> active = new();
        private int transfers;

        // Enter and leave are both protected by the request budget lock.
        public bool TryEnter(IPAddress address)
        {
            var count = active.GetValueOrDefault(address);
            if (transfers >= capacity || count >= perIp) return false;
            transfers++;
            active[address] = count + 1;
            return true;
        }

        public void Leave(IPAddress address)
        {
            transfers--;
            if (--active[address] == 0) active.Remove(address);
        }
    }
    // Short bounded slices cannot consume the slots for ZIPs and whole addons.
    // All transfers still share one byte budget and the same attempt counters.
    private readonly Slots downloads = new(4, 8);
    private readonly Slots slices = new(12, 24);
    private Attempts total = new();
    private long resetAt;
    private readonly SemaphoreSlim turn = new(1, 1);
    private readonly int busyMbps;
    private readonly int quietMbps;
    private long quietUntil;
    private long nextWrite;
    private int previousMbps;

    internal int DownloadMbps => Stopwatch.GetTimestamp() < Volatile.Read(ref quietUntil) ? quietMbps : busyMbps;

    internal ServerModBandwidth(IConfiguration configuration)
    {
        static int? Rate(string? text) => int.TryParse(text, out var rate) && rate is >= 1 and <= 10_000 ? rate : null;
        var busy = configuration["ServerMods:DownloadMbps"];
        var quiet = configuration["ServerMods:QuietDownloadMbps"];
        busyMbps = Rate(busy) ?? 500;
        // A single configured limit stays fixed unless the operator opts into a second rate.
        quietMbps = Rate(quiet) ?? (busy is null && quiet is null ? 800 : busyMbps);
    }

    internal void SetPlayers(int? players, TimeSpan age)
    {
        // Expire on the monotonic clock even if polling stalls or stops entirely.
        var lifetime = TimeSpan.FromSeconds(45);
        var until = players is >= 0 and < 10 && age >= TimeSpan.Zero && age < lifetime
            ? Stopwatch.GetTimestamp() + (long)((lifetime - age).TotalSeconds * Stopwatch.Frequency)
            : 0;
        Volatile.Write(ref quietUntil, until);
    }

    // Defer lookup and file access until the request has passed both guards.
    internal IResult Limit(Func<IResult> payload) => new Request(this, payload, downloads);
    internal IResult Slice(Func<IResult> payload) => new Request(this, payload, slices);
    internal IResult Metadata(Func<IResult> describe) => new Request(this, describe, null);

    // Return zero when admitted, otherwise the delay in seconds before retrying.
    private int Enter(IPAddress address, Slots? slots)
    {
        lock (attempts)
        {
            var now = Environment.TickCount64;
            if (now >= resetAt)
            {
                attempts.Clear();
                total = new();
                resetAt = now + 10_000;
            }

            // Check global capacity before inserting a new IP. At most 768 + 64
            // addresses fit in a window, and only active transfers outlive it.
            var wait = (int)((resetAt - now + 999) / 1000);
            if (slots is not null ? total.Downloads >= 768 : total.Metadata >= 64) return wait;
            if (!attempts.TryGetValue(address, out var client)) attempts.Add(address, client = new());
            if (slots is null)
            {
                if (client.Metadata >= 12) return wait;
                client.Metadata++;
                total.Metadata++;
                return 0;
            }

            // Allow a complete sequential install, including retries and small mods.
            if (client.Downloads >= 256) return wait;
            client.Downloads++;
            total.Downloads++;
            return slots.TryEnter(address) ? 0 : 5;
        }
    }

    private sealed class Request(ServerModBandwidth bandwidth, Func<IResult> create, Slots? slots) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            // Use the connection peer supplied by IIS, never a client-provided header.
            var address = http.Connection.RemoteIpAddress ?? IPAddress.None;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var retry = bandwidth.Enter(address, slots);
            if (retry > 0)
            {
                http.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await Results.Text($"Mod downloads are busy. Please try again in {retry} {(retry == 1 ? "second" : "seconds")}.",
                    statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(http);
                return;
            }
            if (slots is null)
            {
                await create().ExecuteAsync(http);
                return;
            }

            var original = http.Response.Body;
            try
            {
                var payload = create();
                http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                // Replacing Body also sends ASP.NET physical file ranges through our stream.
                // Coalesce small synchronous ZIP headers so they don't each need a turn.
                var output = new BufferedStream(new PacedStream(bandwidth, original, http.RequestAborted), 64 * 1024);
                http.Response.Body = output;
                await payload.ExecuteAsync(http);
                await output.FlushAsync(http.RequestAborted);
            }
            finally
            {
                http.Response.Body = original;
                lock (bandwidth.attempts) slots.Leave(address);
            }
        }
    }

    // Each active transfer queues at most one chunk. Only the head waits on a timer.
    // Release the turn before network I/O so a slow client cannot stall other clients.
    private async ValueTask<int> WaitForTurn(int remaining, CancellationToken ct)
    {
        await turn.WaitAsync(ct);
        try
        {
            // Re-evaluate after queuing. Existing downloads follow a player-count
            // change on their next chunk without reconnecting.
            var rate = DownloadMbps;
            var bytesPerSecond = rate * 125_000;
            var bytes = Math.Min(remaining, Math.Min(256 * 1024, bytesPerSecond / 32));
            var now = Stopwatch.GetTimestamp();
            // Accommodate up to 20 ms of Windows timer jitter. Start from zero
            // credit after an idle period or rate change.
            var start = rate != previousMbps || now - nextWrite > Stopwatch.Frequency / 50 ? now : nextWrite;
            var due = start + (bytes * Stopwatch.Frequency + bytesPerSecond - 1) / bytesPerSecond;
            while (due > now)
            {
                await Task.Delay((int)Math.Ceiling((due - now) * 1000d / Stopwatch.Frequency), ct);
                now = Stopwatch.GetTimestamp();
            }
            previousMbps = rate;
            nextWrite = due;
            return bytes;
        }
        finally { turn.Release(); }
    }

    private sealed class PacedStream(ServerModBandwidth bandwidth, Stream destination, CancellationToken aborted) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = cancellationToken.CanBeCanceled && cancellationToken != aborted && aborted.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, aborted) : null;
            var ct = linked?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : aborted);
            while (!buffer.IsEmpty)
            {
                var count = await bandwidth.WaitForTurn(buffer.Length, ct);
                await destination.WriteAsync(buffer[..count], ct);
                buffer = buffer[count..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer, offset, count, aborted).GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken ct) => destination.FlushAsync(ct.CanBeCanceled ? ct : aborted);
        public override void Flush() => FlushAsync(aborted).GetAwaiter().GetResult();
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
