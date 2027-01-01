using System.Diagnostics;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal sealed class ServerLogJob(NpgsqlDataSource db,IConfiguration config,ILogger<ServerLogJob> logger):BackgroundService
{
    // Persist only allowlisted state and counters. No server paths, launch
    // arguments, archive names or exception details leave the machine.
    private async Task Status(string state,string[] roots,int added,int deferred,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            UPDATE gc.game_host_status SET log_archive=jsonb_build_object('state',$1::text,'roots',$2::int,
                'added',$3::int,'deferred',$4::int,'checked',now()) WHERE singleton
            """);
        q.Parameters.AddWithValue(state);q.Parameters.AddWithValue(roots.Count(Directory.Exists));
        q.Parameters.AddWithValue(added);q.Parameters.AddWithValue(deferred);
        q.CommandTimeout=5;
        await q.ExecuteNonQueryAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var profile=config["Delivery:ProfilePath"]!;
        var archive=config["Ingest:ArchivePath"]!;
        var roots=GameHostMonitor.LogRoots(config,profile);
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            string state="deferred";
            int added=0,deferred=0;
            try
            {
                if(!Directory.Exists(archive)){state="no-archive";continue;}
                var cleanup=await ServerLogArchive.Expire(db,archive,ct);
                deferred=cleanup.Deferred;
                if(cleanup.Deferred>0)logger.LogWarning("{Count} expired engine archives deferred",cleanup.Deferred);
                var server=await OutboxDelivery.ProfileServer(profile,Guid.TryParse(config["Ingest:ServerId"],out var id)?id:null,ct);
                if(server==null){state="no-profile";continue;}
                // Never finalize an active process or guess between multiple servers.
                var processes=Process.GetProcessesByName("ArmaReforgerServer");
                DateTime? active=null;
                try
                {
                    if(processes.Length>1){state="multiple-servers";continue;}
                    if(processes.Length==1)active=processes[0].StartTime.ToUniversalTime();
                }
                finally {foreach(var p in processes)p.Dispose();}
                var result=await ServerLogArchive.Collect(db,archive,server.Value,roots,active,ct);
                added=result.Added;deferred+=result.Deferred;
                deferred+=await ServerLogArchive.RecoverReasons(db,archive,server.Value,ct);
                state="ready";
                if(result.Added>0)logger.LogInformation("Archived {Count} finished engine log sets",result.Added);
                if(result.Deferred>0)logger.LogWarning("{Count} engine log sets deferred",result.Deferred);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
            catch(Exception e){logger.LogWarning("Engine log archival deferred ({Cause})",e.GetType().Name);}
            finally
            {
                if(!ct.IsCancellationRequested)
                {
                    try { await Status(state,roots,added,deferred,ct); }
                    catch(Exception e){logger.LogWarning("Engine log status unavailable ({Cause})",e.GetType().Name);}
                }
            }
        }while(await timer.WaitForNextTickAsync(ct));
    }
}
