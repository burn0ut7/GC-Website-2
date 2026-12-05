using GC.Infrastructure;
using Npgsql;
using Quartz;

namespace GC.Worker;

[DisallowConcurrentExecution]
public sealed class DeliveryJob(NpgsqlDataSource database,IConfiguration configuration):IJob
{
    public async ValueTask Execute(IJobExecutionContext context,CancellationToken token)
    {
        if(!configuration.GetValue<bool>("Delivery:Enabled"))return;
        await OutboxDelivery.Deliver(database,configuration["Delivery:ProfilePath"]!,configuration["Ingest:ArchivePath"]!,
            Guid.TryParse(configuration["Ingest:ServerId"],out var server) ? server : null,token,
            localLaunchProfile:LobbyLauncherInstall.IsGameHost);
    }
}
