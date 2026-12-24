using GC.Infrastructure;
using Npgsql;
using Quartz;

namespace GC.Worker;

[DisallowConcurrentExecution]
public sealed class ReplayRetentionJob(NpgsqlDataSource database, IConfiguration config,
    ILogger<ReplayRetentionJob> log) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken token)
    {
        if (!config.GetValue<bool>("Telemetry:Enabled")) return;
        var profile = config.GetValue<bool>("Delivery:Enabled") ? config["Delivery:ProfilePath"] : null;
        var result = await ReplayRetention.Run(database, config["Ingest:ArchivePath"]!, profile,
            Guid.TryParse(config["Ingest:ServerId"], out var id) ? id : null, token);
        log.LogInformation("Replay retention retired {Retired} batches, cleared {Cleared}, deferred {Deferred}",
            result.Retired, result.Cleared, result.Deferred);
        await using var heartbeat = database.CreateCommand("""
            INSERT INTO gc.worker_heartbeat(name,last_seen_at) VALUES ('replay-retention',now())
            ON CONFLICT (name) DO UPDATE SET last_seen_at=excluded.last_seen_at
            """);
        await heartbeat.ExecuteNonQueryAsync(token);
    }
}
