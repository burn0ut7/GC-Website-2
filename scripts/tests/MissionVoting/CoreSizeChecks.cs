using GC.Infrastructure;
using GC.Web;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal sealed class CoreSizeChecks : HttpMessageHandler,IHttpClientFactory
{
    public HttpClient CreateClient(string name)=>new(this,false){BaseAddress=new Uri("https://example.invalid/")};
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));

    public static async Task Run(NpgsqlDataSource db, Guid mission)
    {
        const string root=MissionMods.CorePackId, addon="1234567890ABCDEF", shared="AAAAAAAAAAAAAAAA", extra="BBBBBBBBBBBBBBBB";
        var folder=Directory.CreateTempSubdirectory("gc-mission-size-");
        using var client=new CoreSizeChecks();
        using var cache=new MemoryCache(new MemoryCacheOptions());
        using var services=new ServiceCollection().BuildServiceProvider();
        using var mods=new MissionMods(client,cache,services,NullLogger<MissionMods>.Instance);
        ServerModCatalog.Mod Project(string id,params string[] dependencies)
        {
            var file=new FileInfo(Path.Combine(folder.FullName,id+".gproj"));
            File.WriteAllText(file.FullName,$"GameProject {{\n GUID \"{id}\"\n Dependencies {{ "+
                string.Join(" ",dependencies.Select(dep=>$"\"{dep}\""))+" }\n}");
            var manifest=new FileInfo(file.FullName+"_manifest.json");
            File.WriteAllText(manifest.FullName,"{}");
            return new(id,id,id,"1.0",Guid.NewGuid().ToString(),[new(file),new(manifest)]);
        }
        try
        {
            var missionMod=Project(addon,shared,extra,extra);
            var common=Project(shared,"58D0FB3206B6F859","");
            var other=Project(extra,shared);

            await mods.Refresh(db,[Project(root,shared),common,missionMod,other],true,default);
            var expected=new MissionDownload(2,missionMod.Files[0].Size+other.Files[0].Size);
            if(mods.CatalogSizes[mission].BeyondCore!=expected)
                throw new Exception("Offline dependency closure, deduplication or payload size failed");
            await mods.Refresh(db,[Project(root,addon),common,missionMod,other],true,default);
            if(mods.CatalogSizes[mission].BeyondCore!=new MissionDownload(0,0))
                throw new Exception("Updated core did not include nested dependencies");
            await mods.Refresh(db,[Project(root,"CCCCCCCCCCCCCCCC"),common,missionMod,other],true,default);
            if(mods.CatalogSizes[mission].BeyondCore!=new MissionDownload(0,0))
                throw new Exception("Partial lookup erased the last verified core");
            await mods.Refresh(db,[Project(root,shared),common,missionMod,other],true,default);
            if(mods.CatalogSizes[mission].BeyondCore!=expected)
                throw new Exception("Removing a core dependency did not restore the download estimate");
            Console.WriteLine("Beyond Core offline sizes, additions, removals and incomplete refresh passed.");
        }
        finally {folder.Delete(true);}
    }
}
