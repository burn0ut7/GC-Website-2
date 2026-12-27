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
    private readonly Slots slices = new(24, 48);
    private Attempts total = new();
    private long resetAt;
    private readonly Schedule schedule = new();
    internal long GrantedBytes { get { lock (schedule) return schedule.GrantedBytes; } }
    private bool dispatching;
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

            // Check global capacity before inserting a new IP. At most 1152 + 64
            // addresses fit in a window, and only active transfers outlive it.
            var wait = (int)((resetAt - now + 999) / 1000);
            if (slots is not null ? total.Downloads >= 1152 : total.Metadata >= 64) return wait;
            if (!attempts.TryGetValue(address, out var client)) attempts.Add(address, client = new());
            if (slots is null)
            {
                if (client.Metadata >= 12) return wait;
                client.Metadata++;
                total.Metadata++;
                return 0;
            }

            // Allow a complete sequential install, including retries and small mods.
            if (client.Downloads >= 384) return wait;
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
            Schedule.Peer? peer = null;
            try
            {
                var payload = create();
                if (payload is IStatusCodeHttpResult { StatusCode: >= 400 })
                {
                    await payload.ExecuteAsync(http);
                    return;
                }
                lock (bandwidth.schedule)
                {
                    peer = bandwidth.schedule.Join(address, Environment.TickCount64);
                    if (slots == bandwidth.slices)
                        http.Response.Headers["X-GC-Segment-Limit"] = bandwidth.schedule.SegmentLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                // Replacing Body also sends ASP.NET physical file ranges through our stream.
                // Coalesce small synchronous ZIP headers so they don't each need a turn.
                var output = new BufferedStream(new PacedStream(bandwidth, peer, original, http.RequestAborted), 64 * 1024);
                http.Response.Body = output;
                await payload.ExecuteAsync(http);
                await output.FlushAsync(http.RequestAborted);
            }
            finally
            {
                http.Response.Body = original;
                if (peer is not null)
                    lock (bandwidth.schedule) bandwidth.schedule.Leave(peer, Environment.TickCount64);
                lock (bandwidth.attempts) slots.Leave(address);
            }
        }
    }

    // Each address has one place in the ordering, however many connections it opens.
    // Only admitted transfers can submit work, with one outstanding chunk per stream.
    internal sealed class Schedule
    {
        internal const int Chunk = 128 * 1024;
        internal sealed class Turn(int remaining)
        {
            internal int Remaining => remaining;
            internal readonly TaskCompletionSource<int> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal sealed class Peer(long order)
        {
            internal long Order => order;
            internal readonly LinkedList<Turn> Pending = new();
            internal int Requests;
            internal long Expires, Service;
        }

        private readonly Dictionary<IPAddress, Peer> recent = new();
        private readonly List<Peer> active = new();
        private long sequence, serviceFloor, nextSweep;
        internal long GrantedBytes { get; private set; }

        internal int SegmentLimit => Math.Clamp(36 / active.Count, 1, 24);

        internal Peer Join(IPAddress address, long now)
        {
            // Bound recent history to active slots and at most two request windows.
            if (now >= nextSweep)
            {
                foreach (var (key, seen) in recent)
                    if (seen.Requests == 0 && seen.Expires <= now) recent.Remove(key);
                nextSweep = now + 1000;
            }
            if (!recent.TryGetValue(address, out var peer) || (peer.Requests == 0 && peer.Expires <= now))
                recent[address] = peer = new(++sequence);
            if (++peer.Requests == 1)
            {
                peer.Service = Math.Max(peer.Service, serviceFloor);
                active.Add(peer);
                active.Sort((a, b) => a.Order.CompareTo(b.Order));
            }
            return peer;
        }

        internal void Leave(Peer peer, long now)
        {
            if (--peer.Requests != 0) return;
            active.Remove(peer);
            peer.Expires = now + 5000;
        }

        internal LinkedListNode<Turn> Enqueue(Peer peer, int remaining)
        {
            // Allow one competing turn to pass while a single-stream writer
            // resubmits. A stalled connection cannot accrue unbounded credit.
            peer.Service = Math.Max(peer.Service, serviceFloor - 2 * Chunk);
            return peer.Pending.AddLast(new Turn(remaining));
        }

        internal Peer? Next()
        {
            Peer? selected = null;
            foreach (var peer in active)
                if (peer.Pending.Count != 0 && (selected is null || peer.Service < selected.Service))
                    selected = peer;
            return selected;
        }

        internal Turn Grant(Peer peer, int bytes)
        {
            GrantedBytes += bytes;
            // Serve the least charged address. Charging the oldest active address
            // half as much per byte gives it a 2:1 share while both have work.
            serviceFloor = Math.Max(serviceFloor, peer.Service);
            peer.Service += peer == active[0] ? bytes : 2 * bytes;
            var turn = peer.Pending.First!.Value;
            peer.Pending.RemoveFirst();
            return turn;
        }
    }

    private async ValueTask<int> WaitForTurn(Schedule.Peer peer, int remaining, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<Schedule.Turn> node;
        bool start;
        lock (schedule)
        {
            node = schedule.Enqueue(peer, remaining);
            start = !dispatching;
            dispatching = true;
        }
        if (start) _ = Dispatch();
        try { return await node.Value.Ready.Task.WaitAsync(ct); }
        catch (OperationCanceledException)
        {
            lock (schedule) node.List?.Remove(node);
            throw;
        }
        finally { node.Value.Accepted.SetResult(); }
    }

    // One timer for the entire site. Pick the ready address at grant time so
    // disk and network waits never reserve bandwidth or hold the scheduler lock.
    private async Task Dispatch()
    {
        var starting = true;
        while (true)
        {
            int bytes, delay;
            Schedule.Turn? grant = null;
            lock (schedule)
            {
                var peer = schedule.Next();
                if (peer is null) { dispatching = false; return; }
                var rate = DownloadMbps;
                var bytesPerSecond = rate * 125_000;
                bytes = Math.Min(peer.Pending.First!.Value.Remaining, Math.Min(Schedule.Chunk, bytesPerSecond / 32));
                var now = Stopwatch.GetTimestamp();
                var frequency = Stopwatch.Frequency;
                // Carry at most 20 ms across a late Windows timer. Reset the
                // deadline entirely on a rate change or after 50 ms idle.
                if (rate != previousMbps || (starting && now - nextWrite > frequency / 20)) nextWrite = now;
                starting = false;
                previousMbps = rate;
                var due = nextWrite + (bytes * frequency + bytesPerSecond - 1) / bytesPerSecond;
                delay = (int)Math.Ceiling((due - now) * 1000d / frequency);
                if (due <= now)
                {
                    nextWrite = Math.Max(due, now - frequency / 50);
                    grant = schedule.Grant(peer, bytes);
                }
            }
            if (grant is null) await Task.Delay(delay);
            else
            {
                grant.Ready.SetResult(bytes);
                // Hand off before the next grant, without running synchronous ZIP
                // descriptors on the dispatcher or waiting for actual socket I/O.
                await grant.Accepted.Task;
            }
        }
    }

    private sealed class PacedStream(ServerModBandwidth bandwidth, Schedule.Peer peer, Stream destination, CancellationToken aborted) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = cancellationToken.CanBeCanceled && cancellationToken != aborted && aborted.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, aborted) : null;
            var ct = linked?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : aborted);
            while (!buffer.IsEmpty)
            {
                var count = await bandwidth.WaitForTurn(peer, buffer.Length, ct);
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
