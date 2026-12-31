using GC.Infrastructure;
using GC.Worker;

var missions=WorkshopMod.All.Single(m=>m.Key=="Missions");
var ct=CancellationToken.None;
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
        var sha=await source.Git(ct,"rev-parse","origin/dev");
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
if(args is ["--db"])
{
    await using var db=Database.Open(Environment.GetEnvironmentVariable("GC_TEST_DATABASE")!);
    await WorkshopApiTest.Run(db);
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
    if(notes!="Added: New (42 players) by Wade\nRemoved: Old\nUpdated: Retained")throw new Exception("Incorrect changelog");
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
