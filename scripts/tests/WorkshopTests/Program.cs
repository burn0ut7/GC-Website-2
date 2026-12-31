using GC.Infrastructure;
using GC.Worker;

var missions=WorkshopMod.All.Single(m=>m.Key=="Missions");
var ct=CancellationToken.None;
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
