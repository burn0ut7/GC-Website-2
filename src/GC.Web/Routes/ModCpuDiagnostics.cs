using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Npgsql;

namespace GC.Web;

// Invoked only by the authenticated operations workflow. No background sampling,
// query text, usernames, host addresses or player identifiers in the report.
internal static class ModCpuDiagnostics
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    // IIS cannot open individual service process handles on the game host.
    // Use Windows' system-wide accounting snapshot with the existing identity.
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, [Out] byte[] buffer,
        int length, out int returned);

    private static bool Snapshot(byte[] buffer, HashSet<int> ids, Dictionary<int, double> times)
    {
        const int systemProcessInformation = 5;
        if (NtQuerySystemInformation(systemProcessInformation, buffer, buffer.Length, out var length) != 0
            || length > buffer.Length) return false;
        // SYSTEM_PROCESS_INFORMATION on 64-bit Windows: NextEntryOffset,
        // UserTime and KernelTime (100 ns ticks), UniqueProcessId.
        for (int offset = 0; offset <= length - 88;)
        {
            long pid = BitConverter.ToInt64(buffer, offset + 80);
            if (pid is > 0 and <= int.MaxValue && ids.Contains((int)pid))
            {
                long user = BitConverter.ToInt64(buffer, offset + 40);
                long kernel = BitConverter.ToInt64(buffer, offset + 48);
                if (user < 0 || kernel < 0) return false;
                times[(int)pid] = (user + (double)kernel) / TimeSpan.TicksPerMillisecond;
            }
            int next = BitConverter.ToInt32(buffer, offset);
            if (next == 0) return true;
            if (next < 88 || next > length - offset) return false;
            offset += next;
        }
        return false;
    }

    private static (Dictionary<int, double> Times, int Unreadable) Cpu(byte[]? buffer)
    {
        var times = new Dictionary<int, double>();
        if (buffer != null)
        {
            var ids = new HashSet<int>();
            foreach (var process in Process.GetProcessesByName("postgres"))
                using (process) ids.Add(process.Id);
            if (Snapshot(buffer, ids, times) && times.Count > 0)
                return (times, ids.Count - times.Count);
            times.Clear();
        }
        var unreadable = 0;
        foreach (var process in Process.GetProcessesByName("postgres"))
        {
            using (process)
            {
                try { times[process.Id] = process.TotalProcessorTime.TotalMilliseconds; }
                catch (InvalidOperationException) { } // Backend exited during enumeration.
                catch (Win32Exception) { unreadable++; }
            }
        }
        return (times, unreadable);
    }

    internal static async Task<IResult> Sample(HttpContext http, NpgsqlDataSource db, ServerModBandwidth bandwidth)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!Gate.Wait(0)) return Results.StatusCode(429);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            await using var connection = await db.OpenConnectionAsync(ct);
            // Classify only active statements. Idle sessions retain their previous SQL.
            await using var query = new NpgsqlCommand("""
                SELECT a.pid, CASE
                  WHEN a.pid = pg_backend_pid() THEN 'probe'
                  WHEN a.backend_type = 'autovacuum worker' THEN 'autovacuum'
                  WHEN a.backend_type = 'parallel worker' THEN 'parallel'
                  WHEN a.backend_type <> 'client backend' THEN 'maintenance'
                  WHEN a.state IS NULL THEN 'restricted'
                  WHEN a.state <> 'active' THEN 'idle'
                  WHEN a.query ILIKE '%live->>%count%game_host_status%' THEN 'player-count'
                  WHEN a.query ILIKE '%session_version%gc.users%' THEN 'session'
                  WHEN a.query ILIKE '%gc_jobs.%' THEN 'scheduler'
                  WHEN a.query ILIKE '%gc.%mission%' THEN 'missions'
                  WHEN a.query ILIKE '%gc.%replay%' THEN 'replay'
                  WHEN a.query ILIKE '%gc.%' THEN 'other-site'
                  ELSE 'other-active' END,
                  d.xact_commit + d.xact_rollback, d.tup_returned, d.blks_read
                FROM pg_stat_activity a CROSS JOIN pg_stat_database d
                WHERE d.datname = current_database()
                """, connection) { CommandTimeout = 3 };
            var samples = new List<object>();
            var buffer = OperatingSystem.IsWindows() && Environment.Is64BitProcess ? new byte[4 * 1024 * 1024] : null;
            using var web = Process.GetCurrentProcess();
            var previous = new Dictionary<int, double>();
            double lastWeb = 0;
            long lastTime = 0, lastBytes = 0, lastTx = 0, lastRows = 0, lastReads = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            for (var i = 0; i <= 32; i++)
            {
                if (i > 0) await timer.WaitForNextTickAsync(ct);
                var roles = new Dictionary<int, string>();
                long tx = 0, rows = 0, reads = 0;
                await using (var reader = await query.ExecuteReaderAsync(ct))
                {
                    while (await reader.ReadAsync(ct))
                    {
                        roles[reader.GetInt32(0)] = reader.GetString(1);
                        tx = reader.GetInt64(2);
                        rows = reader.GetInt64(3);
                        reads = reader.GetInt64(4);
                    }
                }
                var (times, unreadable) = Cpu(buffer);
                var webTime = web.TotalProcessorTime.TotalMilliseconds;
                var bytes = bandwidth.GrantedBytes;
                var now = Stopwatch.GetTimestamp();
                if (i > 0)
                {
                    var ms = Stopwatch.GetElapsedTime(lastTime, now).TotalMilliseconds;
                    var cpu = new Dictionary<string, double>();
                    foreach (var (pid, value) in times)
                    {
                        if (!previous.TryGetValue(pid, out var before) || value <= before) continue;
                        var group = roles.GetValueOrDefault(pid, "unmatched");
                        cpu[group] = cpu.GetValueOrDefault(group) + Math.Round(value - before, 1);
                    }
                    var observed = times.Keys.Count(previous.ContainsKey);
                    samples.Add(new {
                        utc = DateTime.UtcNow, intervalMs = Math.Round(ms),
                        modMbps = Math.Round((bytes - lastBytes) * .008 / ms, 1),
                        webMs = Math.Round(webTime - lastWeb, 1), logicalProcessors = Environment.ProcessorCount,
                        postgresMs = observed == 0 ? (double?)null : Math.Round(cpu.Values.Sum(), 1), observed,
                        processCount = times.Count, unreadable, cpuMsByEndState = cpu,
                        transactions = tx - lastTx, rowsReturned = rows - lastRows, diskBlocks = reads - lastReads
                    });
                }
                previous = times;
                lastTime = now; lastWeb = webTime; lastBytes = bytes;
                lastTx = tx; lastRows = rows; lastReads = reads;
            }
            return Results.Ok(samples);
        }
        finally { Gate.Release(); }
    }
}
