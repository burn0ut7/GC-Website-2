using System.Diagnostics;
using GC.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace GC.Worker;

internal sealed class GameHostMonitor(NpgsqlDataSource database, IConfiguration config,
    ILogger<GameHostMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                var started = ServerStart();
                Guid? server = null;
                if (started.HasValue)
                    server = await OutboxDelivery.ProfileServer(config["Delivery:ProfilePath"]!,
                        Guid.TryParse(config["Ingest:ServerId"],out var id) ? id : null,token);
                await using var command = database.CreateCommand("""
                    INSERT INTO gc.game_host_status(checked_at,process_started_at,server_id) VALUES(now(),$1,$2)
                    ON CONFLICT(singleton) DO UPDATE SET checked_at=excluded.checked_at,
                        process_started_at=excluded.process_started_at,server_id=excluded.server_id
                    """);
                command.Parameters.AddWithValue(NpgsqlDbType.TimestampTz,(object?)started ?? DBNull.Value);
                command.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server ?? DBNull.Value);
                await command.ExecuteNonQueryAsync(token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Game host status unavailable ({Cause})",e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(token));
    }

    private static DateTime? ServerStart()
    {
        var servers = Process.GetProcessesByName("ArmaReforgerServer");
        try
        {
            // Ambiguous hosts must not associate a different process with this profile.
            return servers.SingleOrDefault()?.StartTime.ToUniversalTime();
        }
        finally { foreach (var process in servers) process.Dispose(); }
    }
}
