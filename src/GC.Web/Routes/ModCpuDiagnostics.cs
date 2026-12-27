using System.ComponentModel;
using System.Diagnostics;
using Npgsql;

namespace GC.Web;

// Invoked only by the authenticated operations workflow. No background sampling,
// query text, usernames, host addresses or player identifiers in the report.
internal static class ModCpuDiagnostics
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static (Dictionary<int, double> Times, int Unreadable) Cpu()
    {
        var times = new Dictionary<int, double>();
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
                var (times, unreadable) = Cpu();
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
                    samples.Add(new {
                        utc = DateTime.UtcNow, intervalMs = Math.Round(ms),
                        modMbps = Math.Round((bytes - lastBytes) * .008 / ms, 1),
                        webMs = Math.Round(webTime - lastWeb, 1), postgresMs = Math.Round(cpu.Values.Sum(), 1),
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
