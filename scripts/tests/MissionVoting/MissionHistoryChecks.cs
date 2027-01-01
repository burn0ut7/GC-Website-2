using GC.Infrastructure;
using GC.Web;
using System.Text.Json;
using Npgsql;

internal static class MissionHistoryChecks
{
    public static async Task Run(NpgsqlDataSource db)
    {
        // This suite already requires a private, disposable gc_vote_test database.
        await Database.Migrate(db);
        var archive=JsonSerializer.SerializeToElement(await MissionHistory.Archive(db,"reforger",default));
        var pbo=JsonSerializer.SerializeToElement(await MissionHistory.Archive(db,"arma3",default));
        if (archive.GetProperty("total").GetInt32()!=1017 || archive.GetProperty("missions").GetArrayLength()!=285 ||
            pbo.GetProperty("total").GetInt32()!=1874 || pbo.GetProperty("linked").GetInt32()!=0)
            throw new Exception("Source totals changed after replay");
        await using (var seed=db.CreateCommand("""
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
            SELECT gen_random_uuid(),repository,target_scenario,source_id,'Missions/Renamed/'||target_scenario||'.conf',
                   name,'','',ARRAY[]::text[],'{"data":{"addonCoverage":"runtime"}}','fixture'
            FROM gc.legacy_missions WHERE state='linked' AND repository='Global-Conflicts-ArmA/gc-reforger-missions'
              AND source_id IN ('0050966DBF47C97D','41815814960EFA30','99E9B3A3BC344847','AA6C8912B575921D');
            """))
            if (await seed.ExecuteNonQueryAsync()!=4) throw new Exception("History fixture missing");
        var media=new List<MissionCatalog.MediaMission>();
        var data=JsonSerializer.SerializeToElement(await MissionCatalog.Browse(db,[],default,media:media));
        var result=data.GetProperty("missions").EnumerateArray().Where(m=>m.GetProperty("hasLegacyEntry").GetBoolean())
            .ToDictionary(m=>m.GetProperty("displayName").GetString());
        // The existing training fixture is also a real archived definition with
        // title-only activity. It must have a warning and no play credit.
        if (result.Count!=5 || result["Proving Grounds"].GetProperty("chartSamples").GetInt32()!=127 ||
            result["Proving Grounds"].GetProperty("playCount").GetInt32()!=0 ||
            result["Stashed Cache"].GetProperty("playCount").GetInt32()!=7 ||
            result["Loose Ends"].GetProperty("playCount").GetInt32()!=3 ||
            result["Kill Zone"].GetProperty("lastPlayedDay").GetString()!="2026-02-22")
            throw new Exception("Archive reconciliation, alias handling or day precision changed");
        var id=result["Spearhead Air Support"].GetProperty("id").GetGuid();
        if (media.Single(m=>m.Id==id).LastPlayed!=null) throw new Exception("Prior credit became recent media activity");
        var old=JsonSerializer.SerializeToElement(await MissionCatalog.PublicPlays(db,id,0,default,"legacy",includeLinks:true));
        var logged=old.GetProperty("plays").EnumerateArray().ToArray();
        if (logged.Length!=3 || logged.Sum(m=>m.GetProperty("credit").GetInt32())!=6 ||
            logged.Any(m=>m.GetProperty("recordUrl").ValueKind!=JsonValueKind.Null))
            throw new Exception("Old totals became individual session records");
        var window=JsonSerializer.SerializeToElement(await MissionCatalog.PublicPlays(db,id,0,default,"legacy",1));
        if (window.GetProperty("plays").GetArrayLength()!=2) throw new Exception("A rolling window claimed an entire prior total");
        var server=Guid.NewGuid();
        var session=Guid.NewGuid();
        async Task Batch(string stream,int revision,object header)
        {
            await using var q=db.CreateCommand("""
                INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
                VALUES($1,$2,$3,$4,$5,'{AA6C8912B575921D}Worlds/Test.ent',1800000000,false,false,0)
                """);
            q.Parameters.AddWithValue(server);
            q.Parameters.AddWithValue(session);
            q.Parameters.AddWithValue(stream);
            q.Parameters.AddWithValue(revision);
            q.Parameters.AddWithValue(JsonSerializer.Serialize(header));
            await q.ExecuteNonQueryAsync();
        }
        async Task Check(int count)
        {
            var summary=JsonSerializer.SerializeToElement(await MissionCatalog.PlaySummary(db,id,default));
            if (summary.GetProperty("plays").GetInt32()!=count || summary.GetProperty("legacyPlayCount").GetInt32()!=6 ||
                summary.GetProperty("nativeRecords").GetInt32()!=count-6)
                throw new Exception("Native session eligibility or deduplication changed");
        }
        await Batch("history",1,new {status="running",connectedPlayers=0,observedSeconds=180,
            scenarioResource="{239EBC4BE53743C4}Missions/Renamed/Test.conf",
            phases=new[]{new {phase="BRIEFING",sessionSeconds=0},new {phase="GAME",sessionSeconds=60},new {phase="POSTGAME",sessionSeconds=120}}});
        await Check(6);
        await Batch("stats",1,new {durationSeconds=180,population=new[]{new {players=10,fromSeconds=0},new {players=0,fromSeconds=60}}});
        await Check(6);
        await Batch("stats",2,new {durationSeconds=180,population=new[]{new {players=5,fromSeconds=60},new {players=0,fromSeconds=120}}});
        await Check(6);
        await using(var launch=db.CreateCommand("""
            INSERT INTO gc.mission_launch_requests(request_id,server_id,catalog_id,requester_identity,status,manifest,
                aar_status,aar_message,aar_capture_server,aar_session)
            VALUES(gen_random_uuid(),$1,$2,'fixture','completed','{}','posted','123',$1,$3)
            """))
        {
            launch.Parameters.AddWithValue(server);launch.Parameters.AddWithValue(id);launch.Parameters.AddWithValue(session);
            await launch.ExecuteNonQueryAsync();
        }
        await Check(7);
        var snapshot=await new GameMissionCatalog(true,TimeProvider.System).Get(db,null,default);
        var cards=snapshot.Ballots.Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
        if (cards.Single(c=>c.GetProperty("id").GetGuid()==id).GetProperty("plays").GetString()!="7" ||
            cards.Single(c=>c.GetProperty("id").GetGuid()==result["Kill Zone"].GetProperty("id").GetGuid())
                .GetProperty("lastPlayed").GetString()!="2026-02-22")
            throw new Exception("Ballot history differs from website history");
        var config=new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Discord:GuildId"]="123456789012345678";
        config["Discord:BotToken"]="fixture";
        using var services=new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config)
            .AddSingleton<DiscordRoleGateway>().BuildServiceProvider();
        using var fake=new Roles();
        var roles=new AccountRoles(config,fake,services.GetRequiredService<DiscordRoleGateway>());
        var access=new DiscordDeveloperAccess(config,fake);
        async Task<bool> Allowed()=>await access.HasAnyRole("111111111111111111",await roles.ReportWriterIds(true,default),default,true);
        if(await Allowed())throw new Exception("Staff received write access");
        config["Discord:StaffRoleId"]="333333333333333333";
        if(await Allowed())throw new Exception("Staff role pin ignored");
        config["Discord:StaffRoleId"]=null;
        fake.MemberRole="444444444444444444";
        if(!await Allowed())throw new Exception("Admin edit access denied");
        var editor=Guid.NewGuid();
        var state=await MissionEdits.Read(db,id,default);
        var edit=new MissionEdits.Input(state.Version,JsonSerializer.SerializeToElement(new {
            description="Staff description",tags=new[]{"Night"},missionType="BROKEN",objectives=new[]{"Defend"}
        }),[],state.Plays.Select(p=>p.Key).ToArray(),[]);
        if(!await MissionEdits.Save(db,id,editor,edit,default) || await MissionEdits.Save(db,id,editor,edit,default))
            throw new Exception("Save or version check failed");
        await using(var sync=db.CreateCommand("""
            UPDATE gc.catalog_missions SET source_hash='next',description='New source',author='New author',
            tags=ARRAY['COOP','Old'],metadata='{"data":{"tags":["Old"],"missionType":"COOP","addonCoverage":"runtime"}}'
            WHERE id=$1
            """))
        {
            sync.Parameters.AddWithValue(id);
            await sync.ExecuteNonQueryAsync();
        }
        var detail=JsonSerializer.SerializeToElement(await MissionCatalog.Detail(db,id,default));
        var tags=detail.GetProperty("tags").Deserialize<string[]>();
        if(detail.GetProperty("description").GetString()!="Staff description" || detail.GetProperty("author").GetString()!="New author"
            || !tags.ToHashSet().SetEquals(["Night","Defend","BROKEN"]) ||
            JsonSerializer.SerializeToElement(await MissionCatalog.PlaySummary(db,id,default)).GetProperty("plays").GetInt32()!=0 ||
            JsonSerializer.SerializeToElement(await MissionCatalog.PublicPlays(db,id,0,default)).GetProperty("plays").GetArrayLength()!=0 ||
            (await new GameMissionCatalog(true,TimeProvider.System).Get(db,null,default)).Ballots.Any(b=>b.Contains(id.ToString())))
            throw new Exception("Overrides, broken status or play removals lost");
        var saved=await MissionEdits.Read(db,id,default);
        if(!await MissionEdits.Save(db,id,editor,new(saved.Version,JsonSerializer.SerializeToElement(new {}),saved.Overrides,[],edit.Remove),default)
            || (await MissionEdits.Read(db,id,default)).Fields.GetProperty("description").GetString()!="New source")
            throw new Exception("Restore failed");
        await Check(7);
        await Batch("stats",3,new {durationSeconds=180,population=new[]{new {players=0,fromSeconds=0}}});
        await Check(7); // A later empty server does not erase an earlier peak.
        await Inventory(db,server);
        var first="AAAAAAAAAAAAAAAA";
        var next="BBBBBBBBBBBBBBBB";
        if((await ScenarioInventory.RecentMods(db,server,[first],default)).Count!=0 ||
           !(await ScenarioInventory.RecentMods(db,server,[first,next],default)).SetEquals([next]) ||
           (await ScenarioInventory.RecentMods(db,server,[first],default)).Count!=0 ||
           !(await ScenarioInventory.RecentMods(db,server,[first,next],default)).SetEquals([next]))
            throw new Exception("Workshop baseline or new mod tracking failed");
        Console.WriteLine("Archive replay, media isolation, prior dates, activity, amendments, ballot parity and inventory changes passed.");
    }

    private static async Task Inventory(NpgsqlDataSource db,Guid server)
    {
        const string repo="Global-Conflicts-ArmA/gc-reforger-missions";
        await using (var setup=db.CreateCommand("""
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
            SELECT gen_random_uuid(),$1,'BEEF'||lpad(i::text,12,'0'),'CAFE'||lpad(i::text,12,'0'),
                'Missions/Fixture'||i||'.conf','Fixture '||i,'','',ARRAY[]::text[],'{}','test'
            FROM generate_series(1,10) AS i
            """))
        {
            setup.Parameters.AddWithValue(repo);
            await setup.ExecuteNonQueryAsync();
        }
        var index=new Dictionary<string,string>();
        await using (var query=db.CreateCommand("""
            SELECT scenario_guid,scenario_path FROM gc.catalog_missions
            WHERE listed AND available AND repository=$1 AND scenario_guid ~ '^[0-9A-F]{16}$'
            """))
        {
            query.Parameters.AddWithValue(repo);
            await using var reader=await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) index.Add(reader.GetString(0),reader.GetString(1));
        }
        const string key="BEEF000000000001";
        var path=index[key];
        index.Remove(key);
        Task<List<ScenarioInventory.Observation>> Scan() => ScenarioInventory.Observe(db,server,index,default);
        var initial=await Scan();
        if (initial.Any(x=>x.AddedAt!=null || x.ReturnedAt!=null) || initial.Count(x=>!x.Installed)!=1)
            throw new Exception("First scan treated existing headers as new");
        var id=initial.Single(x=>!x.Installed).CatalogId;
        var detail=JsonSerializer.SerializeToElement(await MissionCatalog.Detail(db,id,default));
        if(detail.GetProperty("metadata").GetProperty("addonCoverage").GetString()!="unverified")
            throw new Exception("Missing metadata must remain readable and unverified");
        index[key]=path;
        var arrived=(await Scan()).Single(x=>x.CatalogId==id);
        if (!arrived.Installed || arrived.AddedAt==null || arrived.ReturnedAt!=null ||
            (await Scan()).Single(x=>x.CatalogId==id)!=arrived)
            throw new Exception("First observation is unstable");
        try
        {
            await ScenarioInventory.Observe(db,server,new Dictionary<string,string>{{key,path}},default);
            throw new Exception("Truncated inventory was accepted");
        }
        catch (InvalidDataException) { }
        index.Remove(key);
        if ((await Scan()).Any(x=>x.ReturnedAt!=null)) throw new Exception("Bad scan removed existing scenarios");
        index[key]=path;
        var returned=(await Scan()).Single(x=>x.CatalogId==id);
        if (!returned.Installed || returned.ReturnedAt==null || returned.AddedAt!=arrived.AddedAt)
            throw new Exception("Reinstallation lost original observation");
    }
}

sealed class Roles : HttpMessageHandler, IHttpClientFactory
{
    public string MemberRole="222222222222222222";
    public HttpClient CreateClient(string name)=>new(this,false);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var json=request.RequestUri.AbsolutePath.EndsWith("/roles")
            ? """[{"id":"222222222222222222","name":"Staff","position":1,"color":0},{"id":"444444444444444444","name":"Admin","position":2,"color":0}]"""
            : JsonSerializer.Serialize(new {user=new {id="111111111111111111"},roles=new[]{MemberRole}});
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new StringContent(json)});
    }
}
