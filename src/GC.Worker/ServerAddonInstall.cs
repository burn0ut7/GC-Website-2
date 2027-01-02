using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

internal sealed class ServerAddonInstall(NpgsqlDataSource db,IConfiguration config,ILogger<ServerAddonInstall> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var root=config["GameHost:AddonsPath"] ?? Path.GetFullPath(Path.Combine(config["Delivery:ProfilePath"]!,"..","addons"));
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
        while(await timer.WaitForNextTickAsync(ct))
        {
            try {await Tick(db,root,ct);}
            catch(Exception e) when(!ct.IsCancellationRequested){log.LogError(e,"Server addon installation failed");}
        }
    }

    // Finish the build and hand it to the folder installer in one transaction.
    internal static async Task CompleteBuild(NpgsqlDataSource db,Guid run,CancellationToken ct)
    {
        await using var finish=db.CreateCommand("""
            WITH queued AS (
              UPDATE gc.server_addon_state a SET state='requested',operation=gen_random_uuid(),
                target=r.id,requested_by=r.requested_by,updated_at=now(),detail='Installing verified add-ons…'
              FROM gc.workshop_runs r JOIN gc.manual_packages p ON r.id=p.id
              WHERE r.id=$1 AND r.state='running' AND r.manual AND r.install_after_build
                AND (a.state IN ('idle','failed') OR (a.state='requested' AND a.updated_at<now()-interval '2 minutes'))
                AND (a.installed IS NULL OR (a.backup IS NOT NULL AND EXISTS(
                  SELECT FROM gc.manual_packages old WHERE old.id=a.installed
                    AND ARRAY(SELECT jsonb_object_keys(old.revisions) ORDER BY 1)=ARRAY(SELECT jsonb_object_keys(p.revisions) ORDER BY 1))))
                AND EXISTS(SELECT FROM gc.game_host_status WHERE checked_at>now()-interval '90 seconds' AND process_started_at IS NULL)
                AND NOT EXISTS(SELECT FROM gc.manual_channel WHERE active IS NOT NULL)
                AND NOT EXISTS(SELECT FROM gc.workshop_releases WHERE state IN ('queued','packing','uploading'))
              RETURNING a.target
            )
            UPDATE gc.workshop_runs SET state='complete',updated_at=now(),
              detail=CASE WHEN EXISTS(SELECT FROM queued) THEN 'Build verified. Waiting for server installation.'
                WHEN install_after_build THEN 'Built but not installed. Check the server is stopped and retry installation.'
                ELSE 'Build saved. Install on server to distribute it.' END
              WHERE id=$1 AND manual AND state='running' AND EXISTS(SELECT FROM gc.manual_packages WHERE id=$1)
            """);
        finish.Parameters.AddWithValue(run);
        if(await finish.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("No verified server package.");
    }

    internal static async Task<Dictionary<string,string>> LaunchBuild(NpgsqlDataSource db,CancellationToken ct)
    {
        await using var query=db.CreateCommand("""
            SELECT a.state, a.installed, p.build_number, p.revisions::text
            FROM gc.server_addon_state a LEFT JOIN gc.manual_packages p ON p.id=a.installed
            """);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct) || row.GetString(0) is "requested" or "applying")
            throw new InvalidDataException("Wait for the server add-on installation to finish.");
        if(row.IsDBNull(1))return new();
        if(row.IsDBNull(2) || row.IsDBNull(3))throw new InvalidDataException("Missing installed build record.");
        var version="0.0."+row.GetInt32(2);
        var revisions=JsonSerializer.Deserialize<Dictionary<string,string>>(row.GetString(3))!;
        var pins=WorkshopMod.All.Where(m=>revisions.ContainsKey(m.Key)).ToDictionary(m=>m.Id,_=>version);
        if(pins.Count==0 || pins.Count!=revisions.Count)throw new InvalidDataException("Invalid installed build selection.");
        return pins;
    }

    // Transitional cleanup for the production upgrade only. Do not overwrite any
    // fresh Workshop downloads or touch a profile in use.
    internal static async Task Retire(NpgsqlDataSource db,string root)
    {
        Offline();
        await using var status=db.CreateCommand("""
            SELECT backup, installed, state FROM gc.server_addon_state
            WHERE NOT EXISTS(SELECT FROM gc.workshop_dispatch)
              AND NOT EXISTS(SELECT FROM gc.workshop_runs WHERE state IN ('requested','running'))
            """);
        Guid? backup;
        await using(var r=await status.ExecuteReaderAsync())
        {
            if(!await r.ReadAsync() || r.GetString(2)!="idle" || r.IsDBNull(0)!=r.IsDBNull(1))
                throw new InvalidOperationException("Server add-ons busy or inconsistent.");
            backup=r.IsDBNull(0)?null:r.GetGuid(0);
        }
        var profile=Directory.GetParent(root)!.FullName;
        var area=Path.Combine(profile,"gc-server-builds");
        static void Safe(string dir)
        {
            if(File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Unexpected link");
        }
        // Only a verified, generated package directory may be passed here.
        static void RemoveGenerated(string parent,string path)
        {
            path=Path.GetFullPath(path);
            if(!string.Equals(Path.GetDirectoryName(path),Path.GetFullPath(parent),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Unexpected parent");
            var dirs=new List<string>{path};
            var files=new List<string>();
            for(var i=0;i<dirs.Count;i++)
            {
                var dir=dirs[i];
                Safe(dir);
                foreach(var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    Safe(entry);
                    if(Directory.Exists(entry))dirs.Add(entry);
                    else files.Add(entry);
                }
            }
            Offline();
            foreach(var file in files){Safe(file);File.Delete(file);}
            for(var i=dirs.Count-1;i>=0;i--){Safe(dirs[i]);Directory.Delete(dirs[i]);}
        }
        var runs=new HashSet<Guid>();
        await using(var builds=db.CreateCommand("SELECT id FROM gc.workshop_runs WHERE manual AND state IN ('failed','complete')"))
        await using(var r=await builds.ExecuteReaderAsync())
            while(await r.ReadAsync())runs.Add(r.GetGuid(0));
        Safe(profile);
        Safe(root);
        if(Directory.Exists(area))Safe(area);
        if(backup.HasValue)
        {
            var saved=Path.Combine(area,backup.Value.ToString("N"));
            Safe(saved);
            var original=Path.Combine(saved,"original");
            Safe(original);
            foreach(var mod in WorkshopMod.All)
            {
                var dir=Installed(original,mod);
                if(Directory.GetDirectories(root,"*_"+mod.Id).Length!=0)
                    throw new IOException("Live folders have changed. Leave Workshop downloads alone.");
                using var data=JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"ServerData.json")));
                var rev=data.RootElement.GetProperty("revision");
                if(data.RootElement.GetProperty("id").GetString()!=mod.Id ||
                   rev.GetProperty("version").GetString()!.StartsWith("0.0.") ||
                   !File.Exists(Path.Combine(dir,"data.pak")) || !File.Exists(Path.Combine(dir,"meta")))
                    throw new InvalidDataException("Original Workshop folder not verified.");
            }
            Offline();
            await using var reset=db.CreateCommand("""
                UPDATE gc.server_addon_state SET state='requested',target=NULL,operation=gen_random_uuid(),updated_at=now()
                WHERE state='idle' AND backup=$1 AND installed IS NOT NULL
                """);
            reset.Parameters.AddWithValue(backup.Value);
            if(await reset.ExecuteNonQueryAsync()!=1)throw new InvalidOperationException();
            await Tick(db,root,default);
            foreach(var mod in WorkshopMod.All)Installed(root,mod);
        }
        // Only known publisher-owned operation folders. Never traverse links, use a
        // wildcard delete, or remove other Workshop copies or an unexpected file.
        if(Directory.Exists(area))
        {
            foreach(var op in Directory.GetDirectories(area))
            {
                if(!Guid.TryParseExact(Path.GetFileName(op),"N",out _))continue;
                Safe(op);
                foreach(var name in new[]{"original","staged"})
                {
                    var parent=Path.Combine(op,name);
                    if(!Directory.Exists(parent))continue;
                    Safe(parent);
                    foreach(var dir in Directory.GetDirectories(parent))
                    {
                        Safe(dir);
                        var mod=WorkshopMod.All.SingleOrDefault(m=>Path.GetFileName(dir).EndsWith("_"+m.Id,StringComparison.OrdinalIgnoreCase));
                        if(mod==null)continue;
                        ValidateFolder(dir);
                        var files=Directory.GetFiles(dir);
                        if(files.Length!=0)
                        {
                            var metaPath=Path.Combine(dir,"meta");
                            if(!File.Exists(metaPath))continue;
                            using var record=JsonDocument.Parse(File.ReadAllText(metaPath));
                            var item=record.RootElement.GetProperty("meta");
                            // Engine update debris in the private copy of build 4. Require
                            // all four artifacts and an independent live Workshop install.
                            if(name=="original" && item.GetProperty("id").GetString()==mod.Id &&
                                new[]{"data.pak","thumbnail.png","resourceDatabase.rdb","addon.gproj"}.All(
                                    part=>File.Exists(Path.Combine(dir,part+"_0.0.4_manifest.json"))))
                            {
                                var live=Installed(root,mod);
                                using var liveData=JsonDocument.Parse(File.ReadAllText(Path.Combine(live,"ServerData.json")));
                                if(liveData.RootElement.GetProperty("id").GetString()!=mod.Id ||
                                   liveData.RootElement.GetProperty("revision").GetProperty("version").GetString()!.StartsWith("0.0.") ||
                                   !File.Exists(Path.Combine(live,"data.pak")))continue;
                                await using var recorded=db.CreateCommand("SELECT EXISTS(SELECT FROM gc.manual_packages WHERE build_number=4 AND revisions ? $1)");
                                recorded.Parameters.AddWithValue(mod.Key);
                                if(await recorded.ExecuteScalarAsync() is not true)continue;
                                RemoveGenerated(parent,dir);
                                continue;
                            }
                            var rev=item.GetProperty("versions")[item.GetProperty("selectedRev").GetInt32()];
                            if(item.GetProperty("id").GetString()!=mod.Id ||
                               !rev.TryGetProperty("changelog",out var change) || change.GetString()!="GC server build")continue;
                            var version=rev.GetProperty("version").GetString();
                            if(version==null || !System.Text.RegularExpressions.Regex.IsMatch(version,@"^0\.0\.\d+$"))continue;
                            var allowed=new HashSet<string>{"ServerData.json","meta"};
                            foreach(var part in new[]{"data.pak","thumbnail.png","resourceDatabase.rdb","addon.gproj"})
                            {
                                allowed.Add(part);
                                allowed.Add(part+"_"+version+"_manifest.json");
                            }
                            if(files.Any(f=>!allowed.Contains(Path.GetFileName(f))) || Directory.GetDirectories(dir).Length>0)continue;
                            foreach(var path in files)File.Delete(path);
                        }
                        Directory.Delete(dir);
                    }
                    if(!Directory.EnumerateFileSystemEntries(parent).Any())Directory.Delete(parent);
                }
                if(!Directory.EnumerateFileSystemEntries(op).Any())Directory.Delete(op);
            }
            if(!Directory.EnumerateFileSystemEntries(area).Any())Directory.Delete(area);
        }
        var purged=0;
        var cache=@"C:\Users\Administrator\AppData\Local\GC Workshop";
        if(Directory.Exists(cache))
        {
            Safe(cache);
            foreach(var mod in WorkshopMod.All)
            {
                var parent=Path.Combine(cache,mod.Key);
                if(!Directory.Exists(parent))continue;
                Safe(parent);
                foreach(var dir in Directory.EnumerateDirectories(parent).ToArray())
                {
                    if(!Guid.TryParseExact(Path.GetFileName(dir),"N",out _))continue;
                    Safe(dir);
                    var notes=Path.Combine(dir,"changes.txt");
                    if(!File.Exists(notes))continue;
                    Safe(notes);
                    var marker=System.Text.RegularExpressions.Regex.Match(File.ReadAllText(notes),@"\A\s*GC [0-9a-f]{12} / ([0-9a-f]{32})\z");
                    if(!marker.Success || !runs.Contains(Guid.ParseExact(marker.Groups[1].Value,"N")))continue;
                    var addon=Path.Combine(dir,"addon");
                    Safe(addon);
                    var project=Path.Combine(addon,"addon.gproj");
                    Safe(project);
                    ReleaseSource.ValidateProject(File.ReadAllText(project),mod);
                    RemoveGenerated(parent,dir);
                    purged++;
                }
            }
        }
        // Limited, anonymous inventory of leftover publisher storage. Never emit paths.
        static string Inventory(string area)
        {
            var seen=new Dictionary<string,int>();
            void Record(string key)=>seen[key]=seen.GetValueOrDefault(key)+1;
            void Visit(string path,int depth)
            {
                Safe(path);
                foreach(var child in Directory.GetFileSystemEntries(path))
                {
                    Safe(child);
                    var name=Path.GetFileName(child);
                    if(Directory.Exists(child))
                    {
                        var kind=depth switch {
                            0 when Guid.TryParseExact(name,"N",out _)=>"operation",
                            1 when name is "staged" or "original"=>name,
                            2 when WorkshopMod.All.Any(m=>name.EndsWith("_"+m.Id,StringComparison.OrdinalIgnoreCase))=>"GC",
                            _=>"other-dir-"+depth
                        };
                        Record(kind);
                        if(!kind.StartsWith("other"))Visit(child,depth+1);
                    }
                    else
                    {
                        var kind=System.Text.RegularExpressions.Regex.IsMatch(name,@"^(?:addon\.gproj|data\.pak|resourceDatabase\.rdb|thumbnail\.png)(?:_0\.0\.\d+_manifest\.json)?$") ||
                            name is "ServerData.json" or "meta" or "build.zip" ? name : "other-file-"+depth;
                        Record(kind);
                    }
                }
            }
            Visit(area,0);
            return "Remaining "+string.Join(", ",seen.Select(p=>p.Key+"="+p.Value));
        }
        await using var report=db.CreateCommand("""
            UPDATE gc.server_addon_state SET detail=$1 WHERE installed IS NULL AND state='idle'
            """);
        report.Parameters.AddWithValue(Directory.Exists(area)?Inventory(area):"Workshop restored. Retired build storage removed. Custom staging folders removed "+purged);
        await report.ExecuteNonQueryAsync();
    }

    static void Offline()
    {
        foreach(var name in new[]{"ArmaReforgerServer","ArmaReforgerServerDiag","ArmaReforgerWorkbenchSteamDiag"})
        {
            var processes=Process.GetProcessesByName(name);
            foreach(var process in processes)process.Dispose();
            if(processes.Length>0)throw new InvalidOperationException("The game server and Workbench must be stopped.");
        }
    }

    internal static Task Tick(NpgsqlDataSource db,string root,CancellationToken ct)=>Apply(db,root,Offline,ct);

    internal static async Task Apply(NpgsqlDataSource db,string root,Action ensureOffline,CancellationToken ct)
    {
        await using var claim=db.CreateCommand("""
            UPDATE gc.server_addon_state SET state='applying',updated_at=now(),detail='Preparing server folders…'
            WHERE state='requested' AND updated_at>now()-interval '2 minutes'
            RETURNING operation,target,installed,backup
            """);
        Guid op,package;
        Guid? previous;
        bool restore,hasInstall;
        await using(var r=await claim.ExecuteReaderAsync(ct))
        {
            if(!await r.ReadAsync(ct))return;
            op=r.GetGuid(0);
            restore=r.IsDBNull(1);
            package=r.GetGuid(restore?2:1);
            previous=r.IsDBNull(3)?null:r.GetGuid(3);
            hasInstall=!r.IsDBNull(2);
        }
        var undo=new Stack<(string From,string To)>();
        var saving=false;
        try
        {
            ensureOffline();
            var parent=Directory.GetParent(root)!.FullName;
            var area=Path.Combine(parent,"gc-server-builds");
            var work=Path.Combine(area,op.ToString("N"));
            if(!Path.IsPathFullyQualified(root)||Directory.Exists(work))throw new IOException("Invalid staging folder");
            foreach(var path in new[]{parent,root,area})
                if(Directory.Exists(path)&&File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Unexpected link");
            Directory.CreateDirectory(work);
            await using var info=db.CreateCommand("SELECT revisions::text,sha256,build_number FROM gc.manual_packages WHERE id=$1");
            info.Parameters.AddWithValue(package);
            string digest,version;
            Dictionary<string,string> revisions;
            await using(var r=await info.ExecuteReaderAsync(ct))
            {
                if(!await r.ReadAsync(ct))throw new InvalidDataException();
                revisions=JsonSerializer.Deserialize<Dictionary<string,string>>(r.GetString(0))!;
                digest=r.GetString(1);
                version="0.0."+r.GetInt32(2);
            }
            var mods=WorkshopMod.All.Where(m=>revisions.ContainsKey(m.Key)).ToArray();
            if(mods.Length==0 || mods.Length!=revisions.Count)throw new InvalidDataException();
            // NTFS moves preserve permissions. Create public files under addons so they
            // inherit the website's read access. Keep archives and backups private.
            if(hasInstall!=previous.HasValue)throw new InvalidDataException("Inconsistent server backup state.");
            var baseline=root;
            if(previous.HasValue)
            {
                var saved=Path.Combine(area,previous.Value.ToString("N"));
                baseline=Path.Combine(saved,"original");
                if(new[]{saved,baseline}.Any(d=>File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint)))
                    throw new IOException("Unexpected backup link");
            }
            var incoming=restore?baseline:Path.Combine(root,".gc-stage-"+op.ToString("N"));
            if(!restore && Directory.Exists(incoming))throw new IOException("Unexpected staging directory");
            if(!restore)
            {
                await using var zipFile=new FileStream(Path.Combine(work,"build.zip"),FileMode.CreateNew,FileAccess.ReadWrite,
                    FileShare.None,65536,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
                await using var read=db.CreateCommand("SELECT payload FROM gc.manual_chunks WHERE package=$1 ORDER BY part");
                read.Parameters.AddWithValue(package);
                await using var reader=await read.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,ct);
                while(await reader.ReadAsync(ct))
                {
                    await using var chunk=reader.GetStream(0);
                    await chunk.CopyToAsync(zipFile,ct);
                }
                zipFile.Position=0;
                if(Convert.ToHexStringLower(await SHA256.HashDataAsync(zipFile,ct))!=digest)throw new InvalidDataException();
                zipFile.Position=0;
                using var archive=new ZipArchive(zipFile,ZipArchiveMode.Read,true);
                foreach(var mod in mods)
                {
                    var original=Installed(baseline,mod);
                    var current=Path.Combine(root,Path.GetFileName(original));
                    var stage=Path.Combine(incoming,Path.GetFileName(current));
                    Directory.CreateDirectory(stage);
                    foreach(var name in new[]{"data.pak","addon.gproj","resourceDatabase.rdb","thumbnail.png"})
                        archive.GetEntry(mod.Id+"/"+name)?.ExtractToFile(Path.Combine(stage,name));
                    AddonLayout.Prepare(original,stage,version,mod,current);
                }
            }
            var moves=mods.Select(mod=>{
                // An interrupted Workshop update may leave no folder or a partial one.
                // Only replace the exact directory recorded in the original backup.
                var current=Path.Combine(root,Path.GetFileName(Installed(baseline,mod)));
                var found=Directory.GetDirectories(root,"*_"+mod.Id);
                if(found.Length>1 || (found.Length==1 && !string.Equals(found[0],current,StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Unexpected server folder name");
                if(found.Length==1)ValidateFolder(current);
                var next=Path.Combine(incoming,Path.GetFileName(current));
                var old=Path.Combine(work,"original",Path.GetFileName(current));
                if(!Directory.Exists(next)||File.GetAttributes(next).HasFlag(FileAttributes.ReparsePoint))throw new IOException();
                ReleaseSource.ValidateProject(File.ReadAllText(Path.Combine(next,"addon.gproj")),mod);

                return (current,next,old);
            }).ToArray();
            Directory.CreateDirectory(Path.Combine(work,"original"));
            foreach(var (current,next,old) in moves)
            {
                ensureOffline();
                if(Directory.Exists(current))
                {
                    Directory.Move(current,old);
                    undo.Push((old,current));
                }
                Directory.Move(next,current);
                undo.Push((current,next));
            }
            await using var finish=db.CreateCommand("""
                WITH switched AS (
                  UPDATE gc.server_addon_state SET state='idle',installed=target,backup=CASE WHEN target IS NULL THEN NULL ELSE coalesce(backup,operation) END,
                    target=NULL,detail=$2,updated_at=now() WHERE operation=$1 AND state='applying'
                  RETURNING installed
                ), logged AS (
                  UPDATE gc.workshop_runs SET detail=$2,updated_at=now()
                  WHERE id=(SELECT installed FROM switched) AND manual AND install_after_build
                )
                SELECT EXISTS(SELECT FROM switched)
                """);
            finish.Parameters.AddWithValue(op);
            finish.Parameters.AddWithValue(restore?"Workshop folders restored. Run the normal updater.":"Server files installed. Players can use the normal updater.");
            saving=true;
            if(await finish.ExecuteScalarAsync(CancellationToken.None) is not true)throw new IOException("Installation state changed");
            if(!restore)
            {
                try { Directory.Delete(incoming); }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException){ Console.Error.WriteLine(e); }
            }
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error);
            if(saving)throw; // Ambiguous database acknowledgement. Never replay a folder swap.
            while(undo.TryPop(out var move))Directory.Move(move.From,move.To);
            await using var failure=db.CreateCommand("""
                WITH failed AS (
                  UPDATE gc.server_addon_state SET state='failed',target=NULL,detail=$2,updated_at=now()
                  WHERE operation=$1 AND state='applying' RETURNING operation
                )
                UPDATE gc.workshop_runs SET detail=$2,updated_at=now()
                WHERE id=$3 AND manual AND install_after_build AND EXISTS(SELECT FROM failed)
                """);
            failure.Parameters.AddWithValue(op);
            failure.Parameters.AddWithValue(error is InvalidOperationException && error.Message.StartsWith("The game")?error.Message:
                "Server files unchanged. Check installed folders, build validation and worker logs.");
            failure.Parameters.AddWithValue(restore?Guid.Empty:package);
            await failure.ExecuteNonQueryAsync(CancellationToken.None);
        }

    }

    static string Installed(string root,WorkshopMod mod)
    {
        var folder=Directory.GetDirectories(root,"*_"+mod.Id).Single();
        ValidateFolder(folder);
        ReleaseSource.ValidateProject(File.ReadAllText(Path.Combine(folder,"addon.gproj")),mod);
        return folder;
    }

    static void ValidateFolder(string folder)
    {
        if(File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
           Directory.EnumerateFileSystemEntries(folder).Any(f=>File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)) ||
           File.Exists(Path.Combine(folder,"gc-addon-update.pending")))throw new IOException("Unexpected server folder");
    }
}
