using GC.Infrastructure;
using GC.Worker;

var missions=WorkshopMod.All.Single(m=>m.Key=="Missions");
var ct=CancellationToken.None;
if(WorkshopMod.All.Any(m=>m.Branch!=(m.Key=="Lobby"?"main":"dev")))throw new Exception("Wrong publisher branch");
var reason=ManualPackage.ValidationFailure("Missions",
    """SCRIPT    (E): @"Scripts/Game/Sarge/Archers/SARGE_ArchersDebrief.c,17": Unknown type 'GC_MissionObjective'""");
if(!reason.Contains("GC_MissionObjective") || !reason.Contains("Lobby") || !reason.Contains("line 17") ||
    ManualPackage.Failure(new IOException("private-value"),"Fetching Lobby").Contains("private-value"))
    throw new Exception("Unexpected build diagnostic");
if(SteamUpdates.UpdateStatus("Update state (0x61) downloading, progress: 58.77 (123 / 234)")!="Downloading · 58%" ||
    SteamUpdates.UpdateStatus("Steam Guard code: private-value")!.Contains("private-value") ||
    SteamUpdates.UpdateStatus("Logging in user example")!=null)throw new Exception("Unsafe Steam progress reporting");
if(args is ["--notes",var directory,var from,var to])
{
    Console.WriteLine(await new ReleaseSource(directory).Notes(missions,from,to,ct));
    return;
}
if(args is ["--builds",var metadata,var steamRoot])
{
    var info=Directory.Exists(metadata)?await new SteamUpdates(metadata,"unused").Metadata(ct):File.ReadAllText(metadata);
    var steam=new SteamUpdates(steamRoot,"test");
    foreach(var id in new[]{SteamUpdates.Game,SteamUpdates.Tools})
    {
        var build=SteamUpdates.PublicBuild(info,id);
        Console.WriteLine($"{id} public build {build}, installed match: {steam.Current(id,build)}");
        if(!steam.Current(id,build) || steam.Current(id,"0"))throw new Exception("Mismatch checking Steam manifests");
    }
    var game=SteamUpdates.PublicBuild(info,SteamUpdates.Game);
    var tools=SteamUpdates.PublicBuild(info,SteamUpdates.Tools);
    if(steam.Pending(info).Length!=0 ||
       !steam.Pending(info.Replace(game,"0")).SequenceEqual([SteamUpdates.Game]) ||
       !steam.Pending(info.Replace(tools,"0")).SequenceEqual([SteamUpdates.Tools]) ||
       !steam.Pending(info.Replace(tools,"0").Replace(game,"0")).SequenceEqual([SteamUpdates.Game,SteamUpdates.Tools]))
        throw new Exception("Wrong app update order");
    Console.WriteLine("Game only, Tools only, neither and both in order passed.");
    return;
}
if(args is ["--missions",var repo,var target])
{
    var source=new ReleaseSource(repo);
    var sha=await source.Git(ct,"rev-parse","origin/dev");
    Console.WriteLine(await ReleasePackage.Stage(source,missions,sha,target,ct));
    return;
}
if(args is ["--server-files",var originalRoot,var archivePath,var testProfile])
{
    await using var database=Database.Open(Environment.GetEnvironmentVariable("GC_TEST_DATABASE")!);
    if(!database.ConnectionString.Contains("Username=publisher_test"))throw new Exception("Disposable database only");
    var root=Path.Combine(testProfile,"addons");
    if(Directory.Exists(root))throw new Exception("Fresh test folder required");
    using var package=System.IO.Compression.ZipFile.OpenRead(archivePath);
    var mods=WorkshopMod.All.Where(m=>package.GetEntry(m.Id+"/data.pak")!=null).ToArray();
    foreach(var mod in WorkshopMod.All)
    {
        var source=Directory.GetDirectories(originalRoot,"*_"+mod.Id).Single();
        var copy=Path.Combine(root,Path.GetFileName(source));
        Directory.CreateDirectory(copy);
        foreach(var file in Directory.GetFiles(source))File.Copy(file,Path.Combine(copy,Path.GetFileName(file)));
    }
    var catalog=new GC.Web.ServerModCatalog(testProfile,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    var priorVersions=catalog.List()!.ToDictionary(m=>m.Id,m=>m.Version);
    Guid build=default;
    string? previousVersion=null;
    foreach(var action in new[]{"install","replace","restore"})
    {
        if(action!="restore")
        {
            build=Guid.NewGuid();
            await using var insert=database.CreateCommand("""
                WITH monitor AS (INSERT INTO gc.game_host_status(checked_at) VALUES(now()) ON CONFLICT(singleton) DO UPDATE SET checked_at=now())
                INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,manual,state,install_after_build)
                VALUES ($1,gen_random_uuid(),gen_random_uuid(),false,true,'running',true)
                """);
            insert.Parameters.AddWithValue(build);
            await insert.ExecuteNonQueryAsync();
            await using var archive=File.OpenRead(archivePath);
            await ManualPackage.Save(database,build,mods.ToDictionary(m=>m.Key,m=>new string('c',40)),archive,ct);
            await ServerAddonInstall.CompleteBuild(database,build,ct);
        }
        else
        {
            var request=new GC.Web.WorkshopAdmin.Request("all",action,build,null,null);
            var response=await GC.Web.ManualDownloads.Queue(database,request,Guid.NewGuid(),ct);
            if(response is not Microsoft.AspNetCore.Http.IStatusCodeHttpResult {StatusCode:200})throw new Exception("Queue failed");
        }
        int checks=0;
        await ServerAddonInstall.Apply(database,root,()=>checks++,ct);
        var check=new GC.Web.ServerModCatalog(testProfile,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var after=check.List()!;
        if(checks!=mods.Length+1 || after.Length!=5 || after.Any(m=>(priorVersions[m.Id]!=m.Version)!=(action!="restore" && mods.Any(a=>a.Id==m.Id))))
            throw new Exception("Wrong catalog after "+action);
        var version=after.Single(m=>m.Id==mods[0].Id).Version;
        if(previousVersion==version)throw new Exception("Version unchanged");
        previousVersion=version;
        Console.WriteLine(action+" passed "+version);
    }
    return;
}
if(args is ["--layout",var installed,var inputZip,var profile])
{
    var root=Path.Combine(profile,"addons");
    if(Directory.Exists(root))throw new Exception("Use an empty test profile");
    using var zip=System.IO.Compression.ZipFile.OpenRead(inputZip);
    foreach(var mod in WorkshopMod.All)
    {
        var original=Directory.GetDirectories(installed,"*_"+mod.Id).Single();
        var destination=Path.Combine(root,Path.GetFileName(original));
        Directory.CreateDirectory(destination);
        var entries=zip.Entries.Where(e=>e.FullName.StartsWith(mod.Id+"/")).ToArray();
        if(entries.Length==0)
        {
            foreach(var file in Directory.GetFiles(original))File.Copy(file,Path.Combine(destination,Path.GetFileName(file)));
            continue;
        }
        foreach(var entry in entries)
        {
            if(entry.Name!=entry.FullName[17..])throw new Exception();
            System.IO.Compression.ZipFileExtensions.ExtractToFile(entry,Path.Combine(destination,entry.Name));
        }
        AddonLayout.Prepare(original,destination,"0.0.1",mod);
        var blocks=new List<(long,int)>();
        try { ReleasePackage.Check(original,mod,(offset,size)=>blocks.Add((offset,size))); }
        catch(InvalidDataException e) when(e.Message.StartsWith("Forbidden release entry")){continue;}
        var data=File.ReadAllBytes(Path.Combine(original,"data.pak"));
        var native=File.ReadAllBytes(Directory.GetFiles(original,"data.pak_*_manifest.json").Single());
        var calculated=AddonLayout.Manifest(data,blocks);
        Console.WriteLine($"{mod.Key} native manifest byte match: {native.SequenceEqual(calculated)}");
        if(!System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(native),System.Text.Json.Nodes.JsonNode.Parse(calculated)))
            throw new Exception("Manifest mismatch");
    }
    var catalog=new GC.Web.ServerModCatalog(profile,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    if(catalog.List()?.Length!=5)throw new Exception("Catalog mismatch");
    Console.WriteLine("Five server folders accepted.");
    return;
}
if(args is ["--manual-zip",var output,..] && args.Length==7)
{
    using var archive=System.IO.Compression.ZipFile.Open(output,System.IO.Compression.ZipArchiveMode.Create);
    foreach(var (mod,dir) in WorkshopMod.All.Zip(args.Skip(2)))
    {
        ReleasePackage.Check(dir,mod);
        ManualPackage.Append(archive,mod,dir);
        Console.WriteLine(mod.Key+" verified and packed.");
    }
    return;
}
if(args is ["--check",var key,var folder])
{
    ReleasePackage.Check(folder,WorkshopMod.All.Single(m=>m.Key==key));
    Console.WriteLine("Package verified.");
    return;
}
if(args is ["--installed",var cache])
{
    foreach(var mod in WorkshopMod.All)
    {
        Console.WriteLine(mod.Key);
        try {ReleasePackage.Check(Directory.GetDirectories(cache,"*_"+mod.Id).Single(),mod);}
        catch(InvalidDataException e){Console.WriteLine(e.Message); Environment.ExitCode=1;}
    }
    return;
}
if(args is ["--public"])
{
    foreach(var mod in WorkshopMod.All)Console.WriteLine($"{mod.Key} {await WorkshopVersion.Read(mod,ct)}");
    return;
}
if(args is ["--local",var addons,var before])
{
    foreach(var mod in WorkshopMod.All)
    {
        var source=new ReleaseSource(Path.Combine(addons,mod.Repository.Split('/')[1]));
        var sha=await source.Git(ct,"rev-parse","origin/"+mod.Branch);
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString());
        try
        {
            Console.WriteLine(await ReleasePackage.Stage(source,mod,sha,root,ct));
            if(mod==missions)Console.WriteLine(await source.Notes(mod,before,sha,ct));
        }
        finally {if(Directory.Exists(root))Directory.Delete(root,true);}
    }
    return;
}
if(args is ["--pack-local",var workbench,var addonPath])
{
    await using var db=Database.Open(Environment.GetEnvironmentVariable("GC_TEST_DATABASE")!);
    Environment.SetEnvironmentVariable("GC_TEST_DATABASE",null);
    if(!db.ConnectionString.Contains("Username=publisher_test"))throw new Exception("Use a disposable publisher_test database.");
    var run=Guid.NewGuid();
    await using var start=db.CreateCommand("""
        INSERT INTO gc.workshop_runs(id,session_id,requested_by,publish,state,manual,manual_mods)
        VALUES($1,gen_random_uuid(),gen_random_uuid(),false,'running',true,$2)
        """);
    start.Parameters.AddWithValue(run);
    start.Parameters.AddWithValue(WorkshopMod.All.Select(m=>m.Key).ToArray());
    await start.ExecuteNonQueryAsync(ct);
    await ManualPackage.Build(db,run,workbench,addonPath,s=>{Console.WriteLine(s);return Task.CompletedTask;},ct);
    await using var result=db.CreateCommand("SELECT bytes FROM gc.manual_packages WHERE id=$1 AND (SELECT count(*) FROM jsonb_object_keys(revisions))=5");
    result.Parameters.AddWithValue(run);
    Console.WriteLine("Saved all five builds: "+(await result.ExecuteScalarAsync(ct)??throw new Exception("Missing package")));
    return;
}
if(args is ["--manual"] or ["--db"] or ["--rehearse",_,_])
{
    await using var db=Database.Open(Environment.GetEnvironmentVariable("GC_TEST_DATABASE")!);
    Environment.SetEnvironmentVariable("GC_TEST_DATABASE",null);
    await WorkshopApiTest.Run(db,args);
    return;
}
var temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString());
try
{
    var git=new ReleaseSource(temp);
    await git.Git(ct,"init");
    void Write(string file,string value)
    {
        var full=Path.Combine(temp,file);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full,value);
    }
    async Task<string> Commit(string message)
    {
        await git.Git(ct,"add","--all");
        await git.Git(ct,"-c","user.name=Test","-c","user.email=test@example.invalid","commit","-m",message);
        return await git.Git(ct,"rev-parse","HEAD");
    }
    void Header(string name)=>Write("Missions/Test/"+name+".conf","GC_MissionHeader {\n World \"{1111111111111111}worlds/Test/"+name+".ent\"\n m_sName \""+name+"\"\n m_sAuthor \"Wade\"\n m_iPlayerCount 42\n}");
    Header("Old");
    Header("Retained");
    Header("Unchanged");
    var a=await Commit("Initial");
    File.Delete(Path.Combine(temp,"Missions/Test/Old.conf"));
    Write("worlds/Test/Retained_Layers/main.layer","change");
    Header("New");
    var b=await Commit("Updates");
    Write("README.md","Documentation only");
    Write(".github/workflows/test.yml","test");
    var docs=await Commit("Docs");
    if(await ReleasePackage.Changed(git,missions,b,docs,ct) || await ReleasePackage.Changed(git,missions,b,b,ct)
       || !await ReleasePackage.Changed(git,missions,a,docs,ct))throw new Exception("Release selection failed");
    Write("external/tool.py","print(1)");
    var tool=await Commit("Developer tool");
    if(await ReleasePackage.Changed(git,WorkshopMod.All.Single(m=>m.Key=="Lobby"),docs,tool,ct))
        throw new Exception("Lobby tooling triggered publish");
    var notes=await git.Notes(missions,a,b,ct);
    Console.WriteLine(notes);
    if(notes!=$"Added missions (1)\n• New (42 players) by Wade\n\nUpdated missions (1)\n• Retained\n\nRemoved missions (1)\n• Old\n\nFull changes: https://github.com/{missions.Repository}/compare/{a}...{b}")throw new Exception("Incorrect changelog");
    var huge=ReleaseSource.MissionNotes(["New"],Enumerable.Range(1,200).Select(i=>"Scenario "+i).ToList(),["Gone"],"link");
    if(huge.Length>1800 || !huge.Contains("Updated missions (200)") || !huge.Contains("• Gone") || !huge.EndsWith("link"))throw new Exception("Long changelog dropped a section");
    var span=await git.Notes(missions,b,docs,ct);
    var header=Path.Combine(temp,"Missions/Test/Unchanged.conf");
    File.WriteAllText(header,File.ReadAllText(header).Replace(" World"," m_aRuntimeAddonIds {\n  \"AAAAAAAAAAAAAAAA\"\n }\n World"));
    var deps=await Commit("Refresh dependencies");
    var grouped=await git.Notes(missions,a,deps,ct);
    if(!grouped.Contains("Updated missions (2)\n• Retained\n• Addon dependencies only (1)") || grouped.Contains("Unchanged"))
        throw new Exception("Dependency-only updates crowded out scenario changes");
    if(!span.Contains("Full changes:") || span.Contains("Added missions"))throw new Exception("Invented a mission change");
    for(var n=0;n<6;n++) {Write("Configs/foo.conf",n.ToString()); await Commit("Update vehicle "+n);}
    var latest=await git.Git(ct,"rev-parse","HEAD");
    var shortNotes=await git.Notes(WorkshopMod.All[0],tool,latest,ct);
    if(shortNotes.Count(c=>c=='•')!=3 || !shortNotes.Contains("Update vehicle 5") || !shortNotes.EndsWith(tool+"..."+latest))
        throw new Exception("Commit highlights or compare link incorrect");
    try {ReleaseSource.ValidateProject(" GUID \"1234567890ABCDEF\"",missions);throw new Exception("Accepted wrong mod");}
    catch(InvalidDataException){}
    Write("test.pak","not an archive");
    try {ReleasePackage.Check(temp,missions);throw new Exception("Accepted broken archive");}
    catch(InvalidDataException){}
    Console.WriteLine("Pass");
}
finally
{
    if(Directory.Exists(temp))
    {
        foreach(var file in Directory.EnumerateFiles(temp,"*",SearchOption.AllDirectories))
            File.SetAttributes(file,FileAttributes.Normal);
        Directory.Delete(temp,true);
    }
}
