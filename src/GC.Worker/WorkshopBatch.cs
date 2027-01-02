using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal static partial class DesktopPublisher
{
    // Build in dependency order so Missions can validate against this run's Lobby.
    // Once staged, each approved item owns its own upload and confirmation loop.
    internal static async Task<bool> Batch(NpgsqlDataSource db,Guid session,bool enabled,
        Func<Func<string,Task>,CancellationToken,Task<string>> update,
        Func<NpgsqlDataSource,Guid,WorkshopMod,CancellationToken,Task> compare,
        Func<Job,Task<Package?>> prepare,Func<Package,Task> send,CancellationToken ct,bool lobbyCycle=false)
    {
        await using var claim=db.CreateCommand("""
            UPDATE gc.workshop_runs SET state='running',updated_at=now()
            WHERE state='requested' AND session_id=$1 AND (NOT publish OR $2)
            RETURNING id,publish,requested_by,test_packages,reviewed,
                EXISTS(SELECT FROM gc.workshop_dispatch WHERE session_id=$1 AND restart_count>0)
            """);
        claim.Parameters.AddWithValue(session);
        claim.Parameters.AddWithValue(enabled);
        Guid run,user;
        bool publish,rehearse,reviewed,restarting;
        await using(var row=await claim.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))return false;
            run=row.GetGuid(0);
            publish=row.GetBoolean(1);
            user=row.GetGuid(2);
            rehearse=row.GetBoolean(3);
            reviewed=row.GetBoolean(4);
            restarting=row.GetBoolean(5);
        }
        async Task Report(string message,string state="running")
        {
            await using var cmd=db.CreateCommand("""
                UPDATE gc.workshop_runs SET state=$2,detail=$3,updated_at=now()
                  WHERE id=$1 AND state='running'
                """);
            cmd.Parameters.AddWithValue(run);
            cmd.Parameters.AddWithValue(state);
            cmd.Parameters.AddWithValue(message);
            if(await cmd.ExecuteNonQueryAsync()!=1)throw new InvalidOperationException("Run no longer active.");
        }
        var updating=true;
        try
        {
            var builds=await update(message=>Report(message),ct);
            updating=false;
            var items=new Dictionary<string,Guid>();
            await using(var query=db.CreateCommand("SELECT mod,id FROM gc.workshop_releases WHERE run_id=$1"))
            {
                query.Parameters.AddWithValue(run);
                await using var row=await query.ExecuteReaderAsync(ct);
                while(await row.ReadAsync(ct))items.Add(row.GetString(0),row.GetGuid(1));
            }
            if(items.Count==0 || (rehearse && items.Count!=WorkshopMod.All.Length))
                throw new InvalidDataException("Invalid release selection.");
            var mods=WorkshopMod.All.Where(m=>items.ContainsKey(m.Key)).ToArray();
            if(!reviewed)
            {
                await Report(builds+" · Checking GitHub and Workshop for each mod…");
                await Task.WhenAll(mods.Select(async mod=>{
                    ct.ThrowIfCancellationRequested();
                    try { await compare(db,items[mod.Key],mod,ct); }
                    catch(Exception e) when(!ct.IsCancellationRequested)
                    {
                        Console.Error.WriteLine(e);
                        if(e is not ReleaseQueue.ComparisonError)
                            await ReleaseQueue.Set(db,items[mod.Key],"failed","Comparison failed. Check GitHub and Workshop availability.",ct);
                    }
                }));
            }
            var packages=new List<Package>();
            var current=0;
            var unknown=0;
            var failed=0;
            var tested=0;
            var published=0;
            foreach(var mod in mods)
            {
                ct.ThrowIfCancellationRequested();
                var id=items[mod.Key];
                await using var query=db.CreateCommand("""
                    SELECT state,estimated,revision,version,notes,upload_attempt,target_version,
                        greatest(processing_until-now(),interval '0'),recovery_mode,stop_requested
                    FROM gc.workshop_releases WHERE id=$1 AND run_id=$2
                    """);
                query.Parameters.AddWithValue(id);
                query.Parameters.AddWithValue(run);
                Job job;
                bool same;
                await using(var row=await query.ExecuteReaderAsync(ct))
                {
                    if(!await row.ReadAsync(ct))throw new InvalidOperationException("Missing release.");
                    var state=row.GetString(0);
                    if(restarting && state!="queued")
                    {
                        if(state=="published")published++;
                        else if(state=="current")current++;
                        else failed++;
                        continue;
                    }
                    if(state=="failed" || (restarting && row.GetBoolean(9))){ failed++;continue; }
                    same=state=="current";
                    if(same){current++;if(!rehearse)continue;}
                    else if(state!="draft" && !(restarting && state=="queued"))throw new InvalidOperationException("Unexpected release state.");
                    else if(row.GetBoolean(1) && !reviewed){unknown++;if(!rehearse)continue;}
                    if(!publish && !rehearse)continue;
                    job=new(id,mod,row.GetString(2),row.GetString(3),row.GetString(4),rehearse,row.GetInt32(5),
                        row.GetFieldValue<TimeSpan>(7),row.GetString(8)=="confirm",lobbyCycle && mod.Key=="Lobby" && publish && reviewed && mods.Length==1);
                    if(job.PreviousAttempts>0 && (!reviewed || rehearse || row.IsDBNull(6) ||
                        row.GetString(6)!=WorkshopUpload.NextVersion(job.Version)))
                        throw new InvalidDataException("Invalid retry target.");
                }
                await Report((rehearse?"Testing ":"Preparing ")+mod.Key+" for Workshop…");
                await using var take=db.CreateCommand("""
                    UPDATE gc.workshop_releases SET state='packing',approved_by=$2,session_id=$3,dry_run=$5,
                      detail='Checking revision and building package…',updated_at=now(),stop_requested=false,
                      retry_at=NULL,upload_phase=''
                    WHERE id=$1 AND revision=$4 AND
                        (($5 AND state IN ('draft','current')) OR (state='draft' AND (NOT estimated OR $6))
                         OR ($7 AND state='queued' AND NOT dry_run AND NOT stop_requested AND session_id=$3
                             AND approved_by=$2 AND recovery_mode<>'blocked'))
                    """);
                take.Parameters.AddWithValue(job.Id);
                take.Parameters.AddWithValue(user);
                take.Parameters.AddWithValue(session);
                take.Parameters.AddWithValue(job.Sha);
                take.Parameters.AddWithValue(job.Test);
                take.Parameters.AddWithValue(reviewed);
                take.Parameters.AddWithValue(restarting);
                if(await take.ExecuteNonQueryAsync(ct)!=1)
                {
                    if(restarting){failed++;continue;}
                    throw new InvalidOperationException("Candidate changed.");
                }
                try
                {
                    var package=await prepare(job);
                    if(package==null){failed++;continue;}
                    if(rehearse)
                    {
                        tested++;
                        if(same)await ReleaseQueue.Set(db,id,"current","Unchanged. Test package passed.",ct);
                    }
                    else packages.Add(package);
                }
                catch(RestartLobby){throw;}
                catch(Exception e) when(!ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine(e);
                    await ReleaseQueue.Set(db,id,"failed","Could not prepare this mod. No upload attempted.",ct);
                    failed++;
                }
            }
            if(packages.Count>0)
            {
                await Report($"Publishing one mod at a time. {packages.Count} in this run. Retries wait for the next available turn.");
                await Task.WhenAll(packages.Select(async package=>{
                    try { await send(package); }
                    catch(RestartLobby){throw;}
                    catch(Exception e) when(!ct.IsCancellationRequested)
                    {
                        Console.Error.WriteLine(e);
                        await ReleaseQueue.Set(db,package.Job.Id,"verify","Publisher interrupted. Check Workshop for this release.",CancellationToken.None);
                    }
                }));
                await using var result=db.CreateCommand("SELECT count(*) FROM gc.workshop_releases WHERE run_id=$1 AND state='published'");
                result.Parameters.AddWithValue(run);
                var total=checked((int)(long)(await result.ExecuteScalarAsync(ct))!);
                failed+=packages.Count-(total-published);
                published=total;
            }
            var summary=rehearse?$"{tested} test packages passed · no uploads":
                publish?$"{published} published":$"{items.Count-current-unknown-failed} changed";
            if(!reviewed)summary+=$" · {current} unchanged · {unknown} need review";
            if(!reviewed && mods.Length<WorkshopMod.All.Length)
                summary+=$" · {WorkshopMod.All.Length-mods.Length} held for existing drafts or unverified uploads";
            if(failed>0)summary+=failed==1?" · 1 needs attention":$" · {failed} need attention";
            await Report(summary,failed>0?"failed":"complete");
        }
        catch(RestartLobby){throw;}
        catch(Exception) when(lobbyCycle && ct.IsCancellationRequested){throw;}
        catch(Exception error) when(lobbyCycle && updating && (error is IOException or SteamUpdates.SetupError || WorkshopUpload.Temporary(error)))
        {
            throw new RestartLobby(SteamUpdates.Failure(error));
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error);
            await using var skip=db.CreateCommand("""
                UPDATE gc.workshop_releases SET state=CASE WHEN state='uploading' THEN 'verify' ELSE 'failed' END,
                    detail=CASE WHEN state='uploading' THEN 'Interrupted. Check Workshop before retrying.'
                      ELSE 'Run stopped before upload.' END,updated_at=now(),retry_at=NULL
                WHERE run_id=$1 AND state IN ('comparing','packing','uploading')
                """);
            skip.Parameters.AddWithValue(run);
            await skip.ExecuteNonQueryAsync();
            await Report(updating?SteamUpdates.Failure(error):"Run interrupted. Check the individual results.","failed");
        }
        return true;
    }
}
