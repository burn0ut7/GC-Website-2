#nullable enable
using GC.Infrastructure;
using GC.Web;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal sealed class CoreSizeChecks : HttpMessageHandler,IHttpClientFactory
{
    public HttpClient CreateClient(string name)=>new(this,false){BaseAddress=new Uri("https://example.invalid/")};
    private bool online;
    private int lookups;
    private Func<string,object[]?>? graph;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        Interlocked.Increment(ref lookups);
        if(!online)return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        var id=request.RequestUri!.AbsolutePath.Trim('/');
        var dependencies=graph is null ? [] : graph(id);
        if (dependencies is null) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        var asset=new {id,name=id,currentVersionSize=500,currentVersionNumber="1",dependencies,
            versions=new[]{new {published=true,version="1",dependenciesCount=dependencies.Length}}};
        var json=System.Text.Json.JsonSerializer.Serialize(new {props=new {pageProps=new {asset}}});
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {Content=new StringContent($"<script id=\"__NEXT_DATA__\">{json}</script>")});
    }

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
            async Task CheckRestart(long? bytes,bool complete,bool estimated)
            {
                using var empty=new MemoryCache(new MemoryCacheOptions());
                using var instance=new MissionMods(client,empty,services,NullLogger<MissionMods>.Instance);
                if(instance.Checked)throw new Exception("New mod resolver already checked");
                await instance.Refresh(db,null,false,default);
                if(!instance.Checked)throw new Exception("Resolver completion was not published with its sizes");
                var size=instance.CatalogSizes[mission];
                if(size.Bytes!=bytes || size.Complete!=complete || size.Estimated!=estimated ||
                    (instance.VerifiedDependencies(mission)!=null)!=complete)
                    throw new Exception($"Unexpected restored size or verification: {size}");
                if(!await instance.WaitForSizes(TimeSpan.Zero,default))
                    throw new Exception("No catalog rebuild notification");
            }
            client.online=true;
            await CheckRestart(500,true,false);
            client.online=false;
            client.lookups=0;
            await CheckRestart(500,true,false);
            if(client.lookups!=0)throw new Exception("Recent Workshop lookups repeated after restart");
            await using(var age=db.CreateCommand("UPDATE gc.workshop_addon_cache SET checked_at=now()-interval '9 minutes'"))
                await age.ExecuteNonQueryAsync();
            await CheckRestart(500,true,false);
            if(client.lookups==0)throw new Exception("Workshop did not renew ahead of expiry");
            await using(var saved=db.CreateCommand("SELECT bool_and(checked_at<now()-interval '8 minutes') FROM gc.workshop_addon_cache"))
                if(await saved.ExecuteScalarAsync() is not true)throw new Exception("Failed renewal extended a cached release");
            client.online=true;
            await CheckRestart(500,true,false);
            client.online=false;
            client.lookups=0;
            await CheckRestart(500,true,false);
            if(client.lookups!=0)throw new Exception("Restart lost early Workshop renewal");
            async Task Age(int hours)
            {
                await using var query=db.CreateCommand($"UPDATE gc.workshop_addon_cache SET checked_at=now()-interval '{hours} hours'");
                await query.ExecuteNonQueryAsync();
            }
            await Age(1);
            await CheckRestart(500,false,true);
            await Age(25);
            await CheckRestart(null,false,false);
            Console.WriteLine("Workshop cache restart, outage, estimate and expiry checks passed.");

            object Child(string id,object? totalFileSize, bool blocked=false, bool hidden=false, bool published=true, string version="1")
                => new {asset=new {id,name="Reported child"},version,blocked,@private=hidden,published,totalFileSize};
            async Task Published(object[] direct, long bytes, bool estimated=false, object[]? nested=null, bool childOnline=false)
            {
                await using var clear=db.CreateCommand("DELETE FROM gc.workshop_addon_cache");
                await clear.ExecuteNonQueryAsync();
                client.online=true;
                client.graph=id=>id switch
                {
                    addon => direct,
                    shared => childOnline ? [] : null,
                    extra => nested,
                    _ => []
                };
                await CheckRestart(bytes,childOnline,estimated);
            }
            await Published([Child(shared,200),Child(shared,200)],700,true);
            client.online=false;
            await CheckRestart(700,false,true);
            await Published([Child(shared,200)],1000,childOnline:true);
            await Published([Child(shared,200),Child(extra,50)],1200,true,[Child(shared,200)]);
            await Published([Child(shared,200),Child(extra,50)],1000,false,[Child(shared,300)]);
            await Published([Child(shared,200),Child(extra,null)],500);
            foreach (var invalid in new[] {Child(shared,-1),Child(shared,0),Child(shared,"200"),Child(shared,200,blocked:true),
                Child(shared,200,hidden:true),Child(shared,200,published:false),Child(shared,200,version:""),new {asset=new {id=shared,name=shared}}})
                await Published([invalid],500);
            client.graph=null;
            Console.WriteLine("Published dependency estimates, restart, verification, conflicts and missing/private sizes passed.");
            var revision=await MissionCatalog.BrowseRevision(db,default);
            var now=DateTimeOffset.UtcNow;
            var media=new MissionCatalog.MediaMission[]{new(mission,"Test","Arland",null)};
            foreach(var size in new[]{250,500})
            {
                var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {missions=new[]{new {id=mission,size}}});
                var before=CatalogBrowseCache.Create(bytes,now,media);
                if(!CatalogBrowseCache.KeepRestored(before,revision,revision,false) ||
                    CatalogBrowseCache.KeepRestored(before,revision,revision,true) ||
                    CatalogBrowseCache.KeepRestored(before,revision,"new",false) ||
                    CatalogBrowseCache.KeepRestored(before with {BuiltAt=now.AddMinutes(-3)},revision,revision,false))
                    throw new Exception("Startup overlay must wait for refresh only on a fresh matching snapshot");
                await CatalogBrowseCache.Save(db,revision,before,default);
                var saved=await CatalogBrowseCache.Restore(db,revision,default);
                if(saved==null || !saved.Json.SequenceEqual(bytes) || !saved.Tag.Equals(before.Tag) ||
                    !saved.Media.SequenceEqual(media))throw new Exception("Catalog restart lost body, validator or media");
            }
            if(await CatalogBrowseCache.Restore(db,"changed",default)!=null)
                throw new Exception("Restored a different mission revision");
            await using(var expire=db.CreateCommand("UPDATE gc.catalog_browse_cache SET built_at=now()-interval '11 minutes'"))
                await expire.ExecuteNonQueryAsync();
            if(await CatalogBrowseCache.Restore(db,revision,default)!=null)
                throw new Exception("Restored an expired catalog");
            Console.WriteLine("Public catalog restart, size replacement, revision and age checks passed.");
        }
        finally {folder.Delete(true);}
    }
}
