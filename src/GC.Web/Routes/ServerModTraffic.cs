using Npgsql;

namespace GC.Web;

// The existing worker samples the local game every ten seconds. Read its single row
// independently of request volume. Never have a downloader query the game server.
internal sealed class ServerModTraffic(NpgsqlDataSource db, ServerModBandwidth bandwidth,
    ILogger<ServerModTraffic> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var failed = false;
        do
        {
            try
            {
                await using var command = db.CreateCommand("""
                    SELECT (live->>'count')::int, now() - checked_at
                    FROM gc.game_host_status WHERE singleton AND process_started_at IS NOT NULL
                    """);
                command.CommandTimeout = 3;
                await using var row = await command.ExecuteReaderAsync(stoppingToken);
                if (await row.ReadAsync(stoppingToken) && !row.IsDBNull(0))
                    bandwidth.SetPlayers(row.GetInt32(0), row.GetTimeSpan(1));
                else bandwidth.SetPlayers(null, TimeSpan.Zero);
                failed = false;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                bandwidth.SetPlayers(null, TimeSpan.Zero);
                if (!failed) logger.LogWarning("Using busy mod download limit. Player count unavailable ({Cause})", error.GetType().Name);
                failed = true;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
