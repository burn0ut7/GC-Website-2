using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GC.Infrastructure;
using GC.Worker;

internal sealed class ServerBuildFixture : IDisposable
{
    public string Profile { get; } = Directory.CreateTempSubdirectory("gc-build-").FullName;
    public string Root => Path.Combine(Profile,"addons");
    readonly Dictionary<string,byte[]> packs=new();

    // Small synthetic PAC1 records exercise the real parser without shipping any game content.
    static byte[] Pack(string key)
    {
        using var data=new MemoryStream();
        using var w=new BinaryWriter(data);
        void Size(int n)=>w.Write(BinaryPrimitives.ReverseEndianness(n));
        w.Write("FORM"u8); Size(0); w.Write("PAC1HEAD"u8); Size(2); w.Write((ushort)3);
        var body=Encoding.UTF8.GetBytes(key+" !Replication.IsServer() || RplSession.Mode() != RplMode.Dedicated $profile: url.StartsWith(\"https://\")");
        w.Write("DATA"u8); Size(body.Length);
        int offset=(int)data.Position;
        w.Write(body);
        w.Write("FILE"u8);
        int sizeAt=(int)data.Position;
        Size(0);
        w.Write((byte)0); w.Write((byte)0); w.Write(2);
        foreach(var name in new[]{"scripts/game/lobby/gc_missionserverconnection.c","scripts/game/lobby/gc_missionclientpayload.c"})
        {
            w.Write((byte)1); w.Write((byte)name.Length); w.Write(Encoding.UTF8.GetBytes(name));
            int length=name.EndsWith("connection.c")?body.Length:0;
            w.Write(offset); w.Write(length); w.Write(length); w.Write(new byte[12]);
        }
        data.Position=sizeAt; Size((int)data.Length-sizeAt-4);
        data.Position=4; Size((int)data.Length-8);
        return data.ToArray();
    }

    public MemoryStream Build()
    {
        var stream=new MemoryStream();
        using var archive=new ZipArchive(stream,ZipArchiveMode.Create,true);
        foreach(var m in WorkshopMod.All)
        {
            var dir=Directory.CreateDirectory(Path.Combine(Root,m.Key+"_"+m.Id)).FullName;
            var revision=new { version="1.0.0",corrupted=false };
            File.WriteAllText(Path.Combine(dir,"meta"),JsonSerializer.Serialize(new {meta=new { id=m.Id,selectedRev=0,versions=new[]{revision} }}));
            File.WriteAllText(Path.Combine(dir,"ServerData.json"),JsonSerializer.Serialize(new { id=m.Id,name=m.Key,revision }),new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(dir,"data.pak"),"original");
            var project=$"GameProject {{\n GUID \"{m.Id}\"\n Dependencies {{ }}\n}}";
            File.WriteAllText(Path.Combine(dir,"addon.gproj"),project);
            void Add(string name,byte[] bytes)
            {
                using var output=archive.CreateEntry(m.Id+"/"+name).Open();
                output.Write(bytes);
            }
            Add("addon.gproj",Encoding.UTF8.GetBytes(project));
            Add("resourceDatabase.rdb",[1,2,3]);
            Add("data.pak",packs[m.Id]=Pack(m.Key));
        }
        return stream;
    }

    public async Task Verify(HttpClient client,string expectedVersion)
    {
        var mods=(await client.GetFromJsonAsync<JsonElement>("/server-mods/catalog")).GetProperty("mods");
        if(mods.GetArrayLength()!=5)throw new Exception("Missing installed mods");
        foreach(var mod in mods.EnumerateArray())
        {
            var id=mod.GetProperty("id").GetString()!;
            var version=mod.GetProperty("version").GetString();
            if(!mod.GetProperty("serverBuild").GetBoolean() || version!=expectedVersion)throw new Exception("Wrong installed revision "+version);
            var bytes=await client.GetByteArrayAsync("/server-mods/install/"+mod.GetProperty("key").GetString()+"?offset=0");
            int pos=0;
            bool found=false;
            foreach(var part in mod.GetProperty("files").EnumerateArray())
            {
                var size=part.GetProperty("size").GetInt32();
                if(part.GetProperty("name").GetString()=="data.pak")found=bytes.AsSpan(pos,size).SequenceEqual(packs[id]);
                pos+=size;
            }
            if(!found || pos!=bytes.Length)throw new Exception("Incomplete download");
        }
        Console.WriteLine("Five custom packages installed automatically and verified through the updater HTTP route.");
    }

    public async Task VerifyLaunch(Dictionary<string,string> pins)
    {
        var batch=Path.Combine(Profile,"Start-GCMission.bat");
        await LobbyLauncherInstall.Ensure(batch,default);
        foreach(var native in new[]{false,true})
        {
            await LobbyLauncherInstall.PrepareConsoleBatch(batch,Profile,default,native);
            var launch=File.ReadAllText(Path.Combine(Profile,"mission.bat"));
            if(!launch.Contains(LobbyLauncherInstall.ServerBuildPlan) ||
               launch.IndexOf(LobbyLauncherInstall.ServerBuildPlan)>launch.IndexOf("Set-Field $template.game mods"))
                throw new Exception("Missing pins in mission launcher");
        }
        File.WriteAllText(Path.Combine(Profile,"plan.ps1"),LobbyLauncherInstall.ServerBuildPlan);
        File.WriteAllText(Path.Combine(Profile,"assignment.json"),JsonSerializer.Serialize(new{serverBuild=pins}));
        var start=new System.Diagnostics.ProcessStartInfo("powershell.exe"){UseShellExecute=false};
        foreach(var arg in new[]{"-NoProfile","-File",Path.GetFullPath("scripts/tests/Test-CustomLaunch.ps1"),Profile})start.ArgumentList.Add(arg);
        using var test=System.Diagnostics.Process.Start(start)!;
        await test.WaitForExitAsync();
        if(test.ExitCode!=0)throw new Exception("Custom launch tests failed");
    }

    public void Dispose()=>Directory.Delete(Profile,true);
}
