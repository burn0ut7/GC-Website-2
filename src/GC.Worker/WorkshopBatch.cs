using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal static partial class DesktopPublisher
{
    internal static async Task<bool> Batch(NpgsqlDataSource db,Guid session,bool enabled,
        Func<Func<string,Task>,CancellationToken,Task<string>> update,
        Func<NpgsqlDataSource,Guid,WorkshopMod,CancellationToken,Task> compare,
        Func<Job,Task> execute,CancellationToken ct)
    {
        await using var claim=db.CreateCommand("""
            UPDATE gc.workshop_runs SET state='running',updated_at=now()
            WHERE state='requested' AND session_id=$1 AND (NOT publish OR $2)
            RETURNING id,publish,requested_by
            """);
        claim.Parameters.AddWithValue(session);
        claim.Parameters.AddWithValue(enabled);
        Guid run,user;
        bool publish;
        await using(var row=await claim.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))return false;
            run=row.GetGuid(0);
            publish=row.GetBoolean(1);
            user=row.GetGuid(2);
        }

        async Task Report(string message,string state="running")
        {
            await using var update=db.CreateCommand("""
                UPDATE gc.workshop_runs SET state=$2,detail=$3,updated_at=now()
                  WHERE id=$1 AND state='running'
                """);
            update.Parameters.AddWithValue(run);
            update.Parameters.AddWithValue(state);
            update.Parameters.AddWithValue(message);
            if(await update.ExecuteNonQueryAsync()!=1)throw new InvalidOperationException("Run no longer active.");
        }

        var phase="updating Steam apps. Check the server console for Steam Guard or an installation error";
        try
        {
            var builds=await update(message=>Report(message),ct);
            var items=new Dictionary<string,Guid>();
            await using(var query=db.CreateCommand("SELECT mod,id FROM gc.workshop_releases WHERE run_id=$1"))
            {
                query.Parameters.AddWithValue(run);
                await using var row=await query.ExecuteReaderAsync(ct);
                while(await row.ReadAsync(ct))items.Add(row.GetString(0),row.GetGuid(1));
            }
            foreach(var mod in WorkshopMod.All)
            {
                phase="comparing "+mod.Key;
                await Report(builds+" · Comparing "+mod.Key+" with Workshop…");
                await compare(db,items[mod.Key],mod,ct);
            }
            var candidates=new List<Job>();
            var unknown=0;
            foreach(var mod in WorkshopMod.All)
            {
                await using var query=db.CreateCommand("""
                    SELECT id,state,estimated,revision,version,notes FROM gc.workshop_releases
                    WHERE run_id=$1 AND mod=$2
                    """);
                query.Parameters.AddWithValue(run);
                query.Parameters.AddWithValue(mod.Key);
                await using var row=await query.ExecuteReaderAsync(ct);
                if(!await row.ReadAsync(ct))throw new InvalidOperationException("Missing release.");
                if(row.GetString(1)=="current")continue;
                if(row.GetString(1)!="draft")throw new InvalidOperationException("Unexpected release state.");
                if(row.GetBoolean(2)){unknown++;continue;}
                candidates.Add(new(row.GetGuid(0),mod,row.GetString(3),row.GetString(4),row.GetString(5),false));
            }
            if(publish)
            {
                foreach(var job in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    phase="publishing "+job.Mod.Key;
                    await Report(builds+" · Building and publishing "+job.Mod.Key+"…");
                    await using var take=db.CreateCommand("""
                        UPDATE gc.workshop_releases SET state='packing',approved_by=$2,session_id=$3,dry_run=false,
                          detail='Checking revision and building package…',updated_at=now()
                        WHERE id=$1 AND state='draft' AND NOT estimated AND revision=$4
                        """);
                    take.Parameters.AddWithValue(job.Id);
                    take.Parameters.AddWithValue(user);
                    take.Parameters.AddWithValue(session);
                    take.Parameters.AddWithValue(job.Sha);
                    if(await take.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Candidate changed.");
                    await execute(job);
                    await using var verified=db.CreateCommand("SELECT state FROM gc.workshop_releases WHERE id=$1");
                    verified.Parameters.AddWithValue(job.Id);
                    if(await verified.ExecuteScalarAsync(ct) as string!="published")
                        throw new InvalidOperationException("Release not verified. Stopped remaining uploads.");
                }
            }
            var count=candidates.Count;
            await Report($"{builds} · {count} {(publish?"published":"changed")} · {items.Count-count-unknown} unchanged · {unknown} awaiting baseline review.","complete");
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error);
            await using var skip=db.CreateCommand("""
                UPDATE gc.workshop_releases SET state='failed',detail='Scan stopped before comparison.',updated_at=now()
                WHERE run_id=$1 AND state='comparing'
                """);
            skip.Parameters.AddWithValue(run);
            await skip.ExecuteNonQueryAsync();
            await Report("Stopped while "+phase+". No further uploads.","failed");
        }
        return true;
    }
}
