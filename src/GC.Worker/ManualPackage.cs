using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal static class ManualPackage
{
    internal sealed class BuildError(string message):Exception(message);

    // Return only known diagnostics. Process output can include local paths and credentials.
    internal static string Failure(Exception error,string step)
    {
        if(error is BuildError)return error.Message;
        var hint=error switch
        {
            OperationCanceledException=>"Build interrupted or timed out. Retry when the publisher is available.",
            UnauthorizedAccessException=>"Check the publisher's folder permissions.",
            IOException io when (io.HResult & 0xffff) is 39 or 112=>"Free disk space on the publisher host.",
            PostgresException pg when pg.SqlState=="42501"=>"Check the worker's database permissions.",
            NpgsqlException=>"Check database availability and storage.",
            InvalidDataException when error.Message=="Server build exceeds updater limit."=>"The updater limit is 2 GiB. Select fewer mods.",
            InvalidOperationException when error.Message=="GitHub changed. Prepare again."=>"GitHub changed during the build. Retry with the new revision.",
            _ when step.StartsWith("Fetching")=>"Check GitHub access and the selected branch.",
            _ when step.Contains("Validating")=>"Check the selected dependencies and the Workbench validation log.",
            _ when step.Contains("Packing")=>"Check Workbench and available disk space.",
            _ when step.Contains("Checking packed")=>"The output failed package verification. Review the publisher log.",
            _=>"Review the publisher log before retrying."
        };
        return "Build stopped. "+hint;
    }

    internal static string ValidationFailure(string mod,string log)
    {
        var issue=System.Text.RegularExpressions.Regex.Match(log,
            @"(?im)SCRIPT\s+\(E\): [^\r\n]*?([a-z0-9_]+\.c)[,(](\d+)[^\r\n]*?(?:Unknown|Bad) type '([a-z0-9_]+)'");
        if(!issue.Success)return $"{mod} failed Workbench validation. Check the script log and add-on dependencies.";
        var type=issue.Groups[3].Value;
        var hint=type is "GC_MissionObjective" or "GC_StaticSentryPost" or "GC_MissionRadioCallComponent"
            ?"Include the current Lobby build with Missions.":"Check the add-on dependencies.";
        return $"{mod} could not find {type} in {issue.Groups[1].Value} at line {issue.Groups[2].Value}. {hint}";
    }

    internal static async Task Build(NpgsqlDataSource db,Guid run,string wb,string addons,Func<string,Task> report,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromHours(3));
        ct=timeout.Token;
        await using var selection=db.CreateCommand("SELECT manual_mods FROM gc.workshop_runs WHERE id=$1 AND manual");
        selection.Parameters.AddWithValue(run);
        var keys=(string[])(await selection.ExecuteScalarAsync(ct))!;
        var mods=WorkshopMod.All.Where(m=>keys.Contains(m.Key)).ToArray();
        if(mods.Length==0 || mods.Length!=keys.Length)throw new InvalidDataException("Invalid selection.");
        var revisions=new Dictionary<string,string>();
        foreach(var mod in mods)
        {
            await report($"Fetching {mod.Key} ({mod.Branch}) from GitHub…");
            revisions[mod.Key]=await ReleaseSource.For(mod).Fetch(mod,ct);
        }
        var path=Path.Combine(ReleaseSource.Root,run.ToString("N")+".zip");
        await using var file=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,
            FileOptions.Asynchronous|FileOptions.DeleteOnClose);
        using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true))
        {
            // WorkshopMod.All is dependency ordered. Prefer this run's verified output over installed versions.
            var search=addons;
            var number=0;
            foreach(var mod in mods)
            {
                number++;
                var job=new DesktopPublisher.Job(run,mod,revisions[mod.Key],"","",true);
                await DesktopPublisher.Execute(db,job,wb,search,ct,true,
                    message=>report($"{number}/{mods.Length} · {mod.Key} · {message}"),packed=>{
                        Append(zip,mod,packed);
                        search=packed+","+search;
                    });
            }
        }
        await report("Saving the verified server build…");
        await Save(db,run,revisions,file,ct);
    }

    internal static void Append(ZipArchive zip,WorkshopMod mod,string packed)
    {
        // Never ship the publishing manifest, contributor details or Workshop cache metadata.
        foreach(var name in new[]{"addon.gproj","data.pak","resourceDatabase.rdb","thumbnail.png"})
        {
            var path=Path.Combine(packed,name);
            if(name=="thumbnail.png" && !File.Exists(path))continue;
            if(new FileInfo(path).Length==0)throw new InvalidDataException(name);
            zip.CreateEntryFromFile(path,mod.Id+"/"+name,CompressionLevel.NoCompression);
        }
        if(Directory.GetFiles(packed,"*.pak",SearchOption.AllDirectories).Length!=1)
            throw new InvalidDataException("Unexpected split package.");
    }

    internal static async Task Save(NpgsqlDataSource db,Guid run,Dictionary<string,string> revisions,Stream file,CancellationToken ct)
    {
        if(file.Length>2L*1024*1024*1024)throw new InvalidDataException("Server build exceeds updater limit.");
        file.Position=0;
        var digest=Convert.ToHexStringLower(await SHA256.HashDataAsync(file,ct));
        file.Position=0;
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var insert=new NpgsqlCommand("""
            INSERT INTO gc.manual_packages(id,revisions,bytes,sha256)
            SELECT id,$2::jsonb,$3,$4 FROM gc.workshop_runs WHERE id=$1 AND manual AND state='running'
            """,conn,tx);
        insert.Parameters.AddWithValue(run);
        insert.Parameters.AddWithValue(JsonSerializer.Serialize(revisions));
        insert.Parameters.AddWithValue(file.Length);
        insert.Parameters.AddWithValue(digest);
        if(await insert.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException();
        var buffer=new byte[1024*1024];
        for(int part=0;file.Position<file.Length;part++)
        {
            var size=(int)Math.Min(buffer.Length,file.Length-file.Position);
            await file.ReadExactlyAsync(buffer.AsMemory(0,size),ct);
            await using var write=new NpgsqlCommand("INSERT INTO gc.manual_chunks VALUES ($1,$2,$3)",conn,tx);
            write.Parameters.AddWithValue(run);
            write.Parameters.AddWithValue(part);
            write.Parameters.AddWithValue(size==buffer.Length?buffer:buffer[..size]);
            await write.ExecuteNonQueryAsync(ct);
        }
        await using var prune=new NpgsqlCommand("""
            DELETE FROM gc.manual_packages WHERE id IS DISTINCT FROM (SELECT active FROM gc.manual_channel)
              AND id IS DISTINCT FROM (SELECT installed FROM gc.server_addon_state)
              AND id IS DISTINCT FROM (SELECT target FROM gc.server_addon_state)
              AND id IN (SELECT id FROM gc.manual_packages ORDER BY built_at DESC OFFSET 3)
            """,conn,tx);
        await prune.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
