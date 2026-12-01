using Npgsql;
using Quartz;

namespace GC.Worker;

public sealed class CatalogRefreshListener(NpgsqlDataSource db, [FromKeyedServices("GC")] ISchedulerFactory schedulers,
    ILogger<CatalogRefreshListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await db.OpenConnectionAsync(stoppingToken);
                await using var listen = new NpgsqlCommand("LISTEN gc_refresh_missions", connection);
                await listen.ExecuteNonQueryAsync(stoppingToken);
                var scheduler = await schedulers.GetScheduler(stoppingToken);
                while (!stoppingToken.IsCancellationRequested)
                {
                    await connection.WaitAsync(stoppingToken);
                    // A fixed trigger key coalesces simultaneous requests across clustered workers.
                    var trigger = TriggerBuilder.Create().WithIdentity("requested-mission-refresh")
                        .ForJob("mission-catalog").StartNow().Build();
                    try { await scheduler.ScheduleJob(trigger, cancellationToken: stoppingToken); }
                    catch (ObjectAlreadyExistsException) { }
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Mission refresh listener disconnected ({Cause}); reconnecting.", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
