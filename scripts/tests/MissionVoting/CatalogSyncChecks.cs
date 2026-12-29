using System.Net;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

internal static class CatalogSyncChecks
{
    private const string Repository="Global-Conflicts-ArmA/test-snapshots";
    private const string Scenario="F11E000000000001";
    private const string Path="Missions/Approved.conf";

    public static async Task Run(NpgsqlDataSource db)
    {
        var repo=new Snapshot();
        using var http=new HttpClient(repo);
        var sync=new CatalogSync(http);
        Task Refresh()=>sync.Sync(db,new CatalogSource(Repository,"dev"),default);
        async Task<(Guid Id,bool Listed,bool Available)> State()
        {
            await using var q=db.CreateCommand("""
                SELECT id,listed,available FROM gc.catalog_missions WHERE repository=$1 AND scenario_guid=$2
                """);
            q.Parameters.AddWithValue(Repository);
            q.Parameters.AddWithValue(Scenario);
            await using var row=await q.ExecuteReaderAsync();
            if (!await row.ReadAsync()) throw new Exception("A deleted header lost its history");
            return (row.GetGuid(0),row.GetBoolean(1),row.GetBoolean(2));
        }
        await Refresh();
        var active=await State();
        if (!active.Listed || !active.Available) throw new Exception("Approved header not listed");
        var version=await MissionCatalog.BrowseRevision(db,default);

        // Neither a truncated tree nor a failed fetch can publish a removal.
        repo.Revision='b';
        repo.Files.Remove(Path);
        repo.Files.Remove(Path+".meta");
        foreach (var error in new[]{"truncated","offline"})
        {
            repo.Error=error;
            try { await Refresh(); throw new Exception("Failed snapshot was accepted"); }
            catch (InvalidOperationException e) when(e.InnerException is InvalidDataException or HttpRequestException) { }
            if (await State()!=active) throw new Exception("Incomplete snapshot removed an active entry");
        }
        repo.Error="";
        repo.Files["Missions/Later.conf"]=Snapshot.Header("Newly listed");
        repo.Files["Missions/Later.conf.meta"]="{F11E000000000003}";
        await Refresh();
        if (await State()!=(active.Id,false,false) || await MissionCatalog.BrowseRevision(db,default)==version)
            throw new Exception("Removed header remained active or failed to invalidate cache");
        if (await MissionCatalog.Detail(db,active.Id,default) is null) throw new Exception("Archived link broke");

        // Simulate the older worker's listed=true archive, with an unchanged SHA.
        await using (var old=db.CreateCommand("UPDATE gc.catalog_missions SET listed=true WHERE id=$1"))
        {
            old.Parameters.AddWithValue(active.Id);
            await old.ExecuteNonQueryAsync();
        }
        await Refresh();
        if (await State()!=(active.Id,false,false)) throw new Exception("Stale archive survived reconciliation");
        var reads=repo.Trees;
        await Refresh();
        if (repo.Trees!=reads) throw new Exception("Pending metadata forced a full refresh on every poll");
        var items=JsonSerializer.SerializeToElement(await MissionCatalog.Browse(db,[],default)).GetProperty("missions").EnumerateArray().ToArray();
        if (items.Single(m=>m.GetProperty("displayName").GetString()=="Keep").GetProperty("lastUpdated").ValueKind!=JsonValueKind.String ||
            items.Single(m=>m.GetProperty("displayName").GetString()=="Newly listed").GetProperty("lastUpdated").ValueKind!=JsonValueKind.Null)
            throw new Exception("Edits and additions were not distinguished");
        if (items.Single(m=>m.GetProperty("displayName").GetString()=="Proving Grounds").GetProperty("type").GetString()!="TRNG")
            throw new Exception("An untyped training-pack header escaped the Training filter");
        if (items.Single(m=>m.GetProperty("displayName").GetString()=="Keep").GetProperty("afterInitialSync").GetBoolean() ||
            !items.Single(m=>m.GetProperty("displayName").GetString()=="Newly listed").GetProperty("afterInitialSync").GetBoolean())
            throw new Exception("Initial repository snapshot confused with later additions");
        if (items.Any(m=>m.GetProperty("id").GetGuid()==active.Id) ||
            !items.Any(m=>m.GetProperty("displayName").GetString()=="Awaiting metadata" &&
                m.GetProperty("availability").GetString()=="Missing scenario ID"))
            throw new Exception("The active list confused deletion with missing metadata");
        var results=JsonSerializer.SerializeToElement(await MissionCatalog.List(db,"Previously approved",null,0,default,null,false,[],
            new CatalogFilters(null,null,null,null,null,null,null,false)));
        if (results.GetProperty("missions").GetArrayLength()!=0) throw new Exception("Search returned an archived header");

        repo.Revision='c';
        repo.Files["Missions/Returned.conf"]=Snapshot.Header("Restored");
        repo.Files["Missions/Returned.conf.meta"]="{"+Scenario+"}";
        await Refresh();
        if (await State()!=active) throw new Exception("Restoring the same scenario changed its ID");
        repo.Revision='d';
        repo.Files["Missions/Returned.conf"]="invalid";
        await Refresh();
        if (await State()!=active) throw new Exception("Malformed live header lost its last good definition");
        repo.Revision='e';
        repo.Files["Missions/Returned.conf"]=Snapshot.Header("Restored");
        repo.Files.Remove("Missions/Returned.conf.meta");
        await Refresh();
        if (await State()!=(active.Id,false,false)) throw new Exception("Lost metadata left a stale scenario listed");
        repo.Revision='f';
        repo.Files["Missions/Returned.conf.meta"]="{"+Scenario+"}";
        await Refresh();
        if (await State()!=active) throw new Exception("Metadata restoration lost scenario identity");
        var final=JsonSerializer.SerializeToElement(await MissionCatalog.Browse(db,[],default)).GetProperty("missions").EnumerateArray();
        if (final.Single(m=>m.GetProperty("id").GetGuid()==active.Id).GetProperty("afterInitialSync").GetBoolean())
            throw new Exception("Returning a baseline mission changed its original addition date");
        Console.WriteLine("GitHub removal, same-commit repair, failed snapshots, pending headers and restoration passed.");
    }

    private sealed class Snapshot : HttpMessageHandler
    {
        internal static string Header(string name)=>$$"""
            GC_MissionHeader {
             World "{BEEF001100220033}Worlds/Fixture.ent"
             m_sName "{{name}}"
            }
            """;
        public char Revision='a';
        public int Trees;
        public string Error="";
        public Dictionary<string,string> Files=new()
        {
            [Path]=Header("Previously approved"), [Path+".meta"]="{"+Scenario+"}",
            ["Missions/Keep.conf"]=Header("Keep"), ["Missions/Keep.conf.meta"]="{F11E000000000002}",
            ["Missions/Pending.conf"]=Header("Awaiting metadata")
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri=request.RequestUri!;
            var sha=new string(Revision,40);
            string body;
            if (uri.AbsolutePath.EndsWith("/git/ref/heads/dev"))
                body=JsonSerializer.Serialize(new {@object=new {sha}});
            else if (uri.AbsolutePath.EndsWith("/git/trees/"+sha))
            {
                Trees++;
                if (Error=="offline") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                body=JsonSerializer.Serialize(new {truncated=Error=="truncated",
                    tree=Files.Keys.Select(path=>new {type="blob",path,sha})});
            }
            else if (uri.Host=="raw.githubusercontent.com") body=Files[uri.AbsolutePath.Split("/"+sha+"/")[1]];
            else throw new Exception("Unexpected request in GitHub fixture");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body)});
        }
    }
}
