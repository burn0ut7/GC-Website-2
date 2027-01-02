using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using GC.Infrastructure;
using GC.Web;
using System.Net;

const string minimi="692AB768AE4E8CEB";
var restored = CatalogSync.Parse("Missions/Restored.conf", $$"""
    GC_MissionHeader {
     World "{0123456789ABCDEF}worlds/Test.ent"
     m_sName "Restored"
     m_aRuntimeAddonIds {
      "{{minimi}}"
      "0123456789ABCDEF"
     }
    }
    """, "{0000000000000001}", null, "fixture");
if (restored.Metadata.GetProperty("requiredAddonIds").Deserialize<string[]>() is not ["0123456789ABCDEF",minimi] ||
    !restored.Tags.Contains(minimi))
    throw new Exception("Runtime add-on missing after catalog import");

var editorOnly = CatalogSync.Parse("Missions/Empty.conf", """
    GC_MissionHeader {
     World "{0123456789ABCDEF}worlds/Test.ent"
     m_sName "Empty"
     m_GC_GeneratedMetadata GC_GeneratedMissionMetadata {
      m_iSchemaVersion 2
      m_sWorld "{0123456789ABCDEF}worlds/Test.ent"
      m_sCaptureScope "world_subscene"
      m_sResourceCoverage "authored_container_graph_partial"
      m_aReferencedAddonIds { "Unused" }
      m_aLoadedAddons {
       GC_MissionMetadataAddon {
        m_sId "Unused"
        m_sGuid "1111111111111111"
        m_sTitle "Editor only"
        m_bReferencedByResource 1
       }
      }
     }
    }
    """, "{0000000000000001}", null, "fixture").Metadata;
if (editorOnly.GetProperty("generated").GetProperty("loadedAddons").GetArrayLength() != 1 ||
    editorOnly.GetProperty("requiredAddonIds").GetArrayLength() != 0 || editorOnly.GetProperty("mods").GetArrayLength() != 0)
    throw new Exception("Editor observations were promoted to requirements");

// Use an empty disposable database with no worker attached.
var connection = new Npgsql.NpgsqlConnectionStringBuilder(args.Single());
if (connection.Host != "127.0.0.1" || connection.Database != "gc_vote_test") throw new ArgumentException();
await using var db = Database.Open(connection.ConnectionString);
await using (var create = db.CreateCommand("CREATE SCHEMA gc")) await create.ExecuteNonQueryAsync();
await Database.Migrate(db);
await using (var seed = db.CreateCommand("""
    INSERT INTO gc.catalog_sources(repository,branch) VALUES ('Global-Conflicts-ArmA/gc-reforger-missions','dev');
    INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
    SELECT gen_random_uuid(),repository,guid,'0123456789ABCDEF','Missions/Test.conf','Test','Test','',ARRAY[]::text[],
        '{"data":{"addonCoverage":"runtime"}}','fixture'
    FROM gc.catalog_sources CROSS JOIN (VALUES ('5C50C66D8367E646'),('A16'),('5C50C66D8367E64Z')) AS scenarios(guid)
    WHERE branch='dev';
    """)) await seed.ExecuteNonQueryAsync();
await using (var empty = db.CreateCommand($"SELECT {MissionCatalog.AddonRootsSql} FROM gc.catalog_missions m LIMIT 1"))
    if (await empty.ExecuteScalarAsync() is not string[] { Length: 0 }) throw new Exception("Empty mission acquired dependencies");
var clock = new TestClock();
var catalog = new GameMissionCatalog(true, clock);
var loads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => catalog.Get(db, null, default)));
var snapshot = loads[0]!;
if (loads.Any(load => load != snapshot)) throw new Exception("Concurrent warmups built separate snapshots");
var page = JsonSerializer.SerializeToElement(snapshot.Candidates(0));
var rows = page.GetProperty("rows");
if (rows.GetArrayLength() != 1) throw new Exception($"Unexpected candidate count {rows.GetArrayLength()}");
var card = JsonSerializer.Deserialize<JsonElement>(rows[0].GetString()!);
if (card.GetProperty("scenario").GetString() != "{5C50C66D8367E646}Missions/Test.conf")
    throw new Exception($"Wrong ballot scenario {card.GetProperty("scenario")}");
var winner = new MissionSelection.VoteWinner(Guid.NewGuid(), card.GetProperty("id").GetGuid());
await using (var stale = db.CreateCommand("""
    UPDATE gc.catalog_missions SET metadata=jsonb_set(metadata,'{data,requiredAddonIds}',to_jsonb($1::text[]))
    WHERE id=$2
    """))
{
    stale.Parameters.AddWithValue(new[] { minimi.ToLowerInvariant(), "0123456789ABCDEF" });
    stale.Parameters.AddWithValue(winner.MissionId);
    await stale.ExecuteNonQueryAsync();
}
var effective = JsonSerializer.SerializeToElement(await MissionCatalog.Detail(db, winner.MissionId, default)).GetProperty("metadata");
foreach (var field in new[] { "requiredAddonIds", "mods" })
    if (effective.GetProperty(field).Deserialize<string[]>()!.Order().ToArray() is not ["0123456789ABCDEF",minimi])
        throw new Exception("Runtime add-on missing from " + field);
if (await MissionSelection.QueueVoteWinner(db, MissionLaunchQueue.LocalLobby, winner, default, true) != "queued")
    throw new Exception("Vote winner was not queued");
await using(var verifyRoots=db.CreateCommand("SELECT manifest->'requiredAddonIds' FROM gc.mission_launch_requests WHERE request_id=$1")){
    verifyRoots.Parameters.AddWithValue(winner.RequestId);
    if(!JsonSerializer.Deserialize<string[]>((string)(await verifyRoots.ExecuteScalarAsync())!)!.Contains(minimi))
        throw new Exception("Launch queue dropped an authored runtime mod");
}
Console.WriteLine("Valid ballot and winner accepted, malformed scenario IDs excluded.");

await using (var more = db.CreateCommand("""
    INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
    SELECT gen_random_uuid(),repository,upper(lpad(to_hex(n),16,'0')),'0123456789ABCDEF','Missions/More.conf',
        'TVT (16-24) Sample ' || n,'Test',repeat('Ã©"',1600),ARRAY['Night','TVT','Test Mod','0123456789ABCDEF'],'{"data":{"missionType":"TVT","mods":["Editor only"],"generated":{"loadedAddons":[{"guid":"0123456789ABCDEF","title":"Test Mod"},{"guid":"1111111111111111","title":"Editor only","referencedByResource":true}]},"addonCoverage":"runtime","requiredAddonIds":["0123456789ABCDEF"]}}','fixture'
    FROM gc.catalog_sources CROSS JOIN generate_series(1,110) n WHERE branch='dev';
    """)) await more.ExecuteNonQueryAsync();
clock.Now += TimeSpan.FromMinutes(1);
var changed = (await catalog.Get(db, null, default))!;
if (changed.Revision == snapshot.Revision || await catalog.Get(db, snapshot.Revision, default) != snapshot)
    throw new Exception("Refresh invalidated a download in progress");
var seen = new HashSet<Guid>();
var offset = 0;
var ballots = 0;
do
{
    var bytes = changed.Pages[offset];
    var batch = JsonSerializer.Deserialize<JsonElement>(bytes);
    var summaries = batch.GetProperty("rows");
    var details = batch.GetProperty("details");
    var cards = batch.GetProperty("ballots");
    if (bytes.Length > 524288 || summaries.GetArrayLength() > 100 || batch.GetProperty("revision").GetString() != changed.Revision
        || summaries.GetArrayLength() != details.GetArrayLength() || summaries.GetArrayLength() != cards.GetArrayLength())
        throw new Exception("Invalid snapshot page");
    static Guid Id(JsonElement row) => JsonSerializer.Deserialize<JsonElement>(row.GetString()!).GetProperty("id").GetGuid();
    for (var i = 0; i < summaries.GetArrayLength(); i++)
    {
        var id = Id(summaries[i]);
        if (!seen.Add(id) || id != Id(details[i])) throw new Exception("Duplicate or mismatched detail");
        if (cards[i].GetString() == "") continue;
        if (id != Id(cards[i])) throw new Exception("Mismatched vote card");
        var sample = JsonSerializer.Deserialize<JsonElement>(cards[i].GetString()!);
        if (sample.GetProperty("name").GetString()!.Contains("Sample") &&
            (sample.GetProperty("author").GetString() != "Test" || sample.GetProperty("missionType").GetString() != "TVT" ||
             sample.GetProperty("tags").GetString() != "Night" || sample.GetProperty("mods").GetString() != "Test Mod" ||
             sample.GetProperty("minPlayers").GetInt32() != 16 || sample.GetProperty("maxPlayers").GetInt32() != 24))
            throw new Exception("Incorrect ballot fields");
        ballots++;
    }
    var next = batch.GetProperty("nextOffset").GetInt32();
    if (next != -1 && next != offset + summaries.GetArrayLength()) throw new Exception("Invalid continuation");
    offset = next;
} while (offset != -1);
if (seen.Count != 113 || ballots != 111 || changed.Pages.Count < 3) throw new Exception("Snapshot coverage");
clock.Now += TimeSpan.FromMinutes(4);
if (await catalog.Get(db, snapshot.Revision, default) != null) throw new Exception("Expired snapshot retained");
Console.WriteLine($"Checked {seen.Count} missions across {changed.Pages.Count} pages, shared builds, refresh and expiry.");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.ClearProviders();
var key = Guid.NewGuid().ToString("N");
builder.Configuration["GameControl:ApiKey"] = key;
builder.Configuration["MissionLaunch:ServerId"] = MissionLaunchQueue.LocalLobby.ToString();
builder.Configuration["MissionLaunch:WorkerKey"] = Guid.NewGuid().ToString("N");
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(catalog);
builder.Services.AddSingleton<DiscordRoleGateway>();
// The integration route group also maps unrelated catalog and Discord handlers.
foreach (var name in new[] { "CatalogBrowseCache", "MissionMods", "AccountRoles", "DiscordDeveloperAccess" })
    builder.Services.AddSingleton(typeof(Integrations).Assembly.GetType("GC.Web." + name, true)!, _ => throw new NotSupportedException());
await using var app = builder.Build();
Integrations.Map(app);
await app.StartAsync();
using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
const string path = "/api/v1/catalog/selection/snapshot";
if ((await http.GetAsync(path)).StatusCode != HttpStatusCode.Unauthorized) throw new Exception("Missing authentication");
http.DefaultRequestHeaders.Authorization = new("Bearer", key);
if ((await http.GetAsync(path + "?offset=1")).StatusCode != HttpStatusCode.BadRequest ||
    (await http.GetAsync(path + "?revision=" + snapshot.Revision)).StatusCode != HttpStatusCode.Conflict)
    throw new Exception("Invalid continuation accepted");
var first = await http.GetFromJsonAsync<JsonElement>(path);
var pinned = first.GetProperty("revision").GetString();
var second = await http.GetFromJsonAsync<JsonElement>($"{path}?revision={pinned}&offset={first.GetProperty("nextOffset")}");
var legacy = await http.GetFromJsonAsync<JsonElement>("/api/v1/catalog/voting?offset=0");
if (second.GetProperty("revision").GetString() != pinned || legacy.GetProperty("rows").GetArrayLength() != 25)
    throw new Exception("Unexpected snapshot or legacy voting response");
await app.StopAsync();
Console.WriteLine("HTTP authentication, continuation, expiry and legacy voting passed.");

var manual = new ManualMissions.Input("Prop Hunt", "{1234567890ABCDEF}Missions/Prop Hunt.conf",
    ["1234567890abcdef","1234567890ABCDEF"], "Prop Hunt");
var creator = await Accounts.SignInDiscord(db,"111111111111111111","Staff fixture",default);
var manualId = await ManualMissions.Create(db, manual, creator, default);
await CoreSizeChecks.Run(db,manualId);
foreach (var bad in new[] { manual, manual with { ScenarioId = "{1111111111111111}../Other.conf" },
    manual with { ScenarioId = "{1111111111111111}Other.conf", ModIds = ["invalid"] } })
{
    try { await ManualMissions.Create(db, bad, creator, default); throw new Exception("Invalid or duplicate manual entry accepted"); }
    catch (ArgumentException) { }
}
await using (var training = db.CreateCommand("""
    INSERT INTO gc.catalog_sources(repository,branch) VALUES ('Global-Conflicts-ArmA/gc-reforger-training','master');
    INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash)
    VALUES ('16f0f387-1caf-4591-a22b-c176a53e2747','Global-Conflicts-ArmA/gc-reforger-training','EF7893ED38F56317',
        'EFFF7BC9EEE34B5D','Missions/TheLocalPub/GCTC_ProvingGrounds.conf','Proving Grounds','','','{}',
        '{"data":{"requiredAddonIds":[]},"repositoryFacts":{"ownerId":"6579047172DCEBB4","packDependencies":["623555110E2B2CA0","6156F2F771D5D73D"]}}','fixture')
    """)) await training.ExecuteNonQueryAsync();
foreach (var (id, expected) in new[] { (manualId, new[] { "1234567890ABCDEF" }),
    (Guid.Parse("16f0f387-1caf-4591-a22b-c176a53e2747"), new[] { "6579047172DCEBB4","623555110E2B2CA0","6156F2F771D5D73D" }) })
{
    var request = new MissionSelection.Launch(Guid.NewGuid(), id, "fixture");
    await MissionSelection.QueueStatus(db, MissionLaunchQueue.LocalLobby, request, default, true);
    await using var query = db.CreateCommand("SELECT manifest->'requiredAddonIds' FROM gc.mission_launch_requests WHERE request_id=$1");
    query.Parameters.AddWithValue(request.RequestId);
    if (!JsonSerializer.Deserialize<string[]>((string)(await query.ExecuteScalarAsync())!)!.SequenceEqual(expected))
        throw new Exception("Wrong Workshop roots");
}
await MissionCatalog.Browse(db, [], default);
await MissionCatalog.Detail(db, manualId, default);
await using(var host=db.CreateCommand("""INSERT INTO gc.game_host_status(checked_at,launch_mods,installed_mods) VALUES(now(),'{"ABCDEF0123456789":"Host gear"}','{"ABCDEF0123456789":"Host gear","1212121212121212":"Disk only"}') ON CONFLICT(singleton) DO UPDATE SET checked_at=now(),launch_mods=excluded.launch_mods,installed_mods=excluded.installed_mods"""))
    await host.ExecuteNonQueryAsync();
var testBuilder=WebApplication.CreateBuilder();
testBuilder.WebHost.UseUrls("http://127.0.0.1:0");
testBuilder.Logging.ClearProviders();
testBuilder.Configuration["MissionLaunch:ServerId"]=MissionLaunchQueue.LocalLobby.ToString();
testBuilder.Configuration["MissionLaunch:WorkerKey"]=Guid.NewGuid().ToString("N");
testBuilder.Services.AddSingleton(db);
testBuilder.Services.AddMemoryCache();
testBuilder.Configuration["Discord:GuildId"]="123456789012345678";
testBuilder.Configuration["Discord:BotToken"]="fixture";
var discordFixture=new Roles {MemberRole="444444444444444444"};
testBuilder.Services.AddHttpClient("discord-roles").ConfigurePrimaryHttpMessageHandler(()=>discordFixture);
testBuilder.Services.AddSingleton<DiscordRoleGateway>();
testBuilder.Services.AddSingleton<AccountRoles>();
testBuilder.Services.AddSingleton<DiscordDeveloperAccess>();
testBuilder.Services.AddHttpClient("reforger-workshop",client=>client.BaseAddress=new Uri("https://example.invalid/"))
    .ConfigurePrimaryHttpMessageHandler(()=>new WorkshopFixture());
testBuilder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
testBuilder.Services.AddAntiforgery(options=>options.HeaderName="X-CSRF-TOKEN");
testBuilder.Services.AddSingleton(typeof(WebMissionLaunch).Assembly.GetType("GC.Web.MissionMods",true)!);
testBuilder.Services.AddAuthorization(o=>{
    foreach(var policyName in new[]{"mission-launch","manual-mission"})
        o.AddPolicy(policyName,policy=>policy.RequireClaim("test","launch"));
});
await using(var web=testBuilder.Build()){
    web.Use(async (http,next)=>{
        http.User=new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim("test",http.Request.Headers["test"].ToString()),new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier,creator.ToString())],"fixture"));
        await next();
    });
    web.UseAuthorization();
    web.MapGet("/fixture/csrf",(HttpContext http,Microsoft.AspNetCore.Antiforgery.IAntiforgery csrf)=>new {token=csrf.GetAndStoreTokens(http).RequestToken});
    WebMissionLaunch.Map(web);
    MissionEditor.Map(web);
    await web.StartAsync();
    using var testHttp=new HttpClient{BaseAddress=new Uri(web.Urls.Single())};
    var endpoint="/api/mission-launch/"+manualId+"/mods";
    testHttp.DefaultRequestHeaders.Add("test","launch");
    var inventory=await testHttp.GetFromJsonAsync<JsonElement>("/api/mission-launch/workshop-modes");
    if(inventory.GetProperty("installed").GetProperty("1212121212121212").GetString()!="Disk only")
        throw new Exception("Missing installed mod picker");
    var discovered=await testHttp.GetFromJsonAsync<JsonElement>("/api/mission-launch/workshop-modes/abcdabcdabcdabcd");
    if(discovered.GetProperty("maps")[0].GetProperty("label").GetString()!="Town" ||
        (await testHttp.GetAsync("/api/mission-launch/workshop-modes/invalid")).StatusCode!=HttpStatusCode.BadRequest)
        throw new Exception("Invalid Workshop lookup");
    Console.WriteLine("Workshop ID lookup and host inventory passed.");
    var options=await testHttp.GetFromJsonAsync<JsonElement>(endpoint);
    if(options.GetProperty("standard").GetBoolean() || options.GetProperty("roots")[0].GetString()!="1234567890ABCDEF" ||
        options.GetProperty("packs").GetProperty("prop").GetProperty("mods").GetProperty("BC87355FAD000001").GetString()!="Prop Hunt" ||
        options.GetProperty("baseline")[0].GetString()!="ABCDEF0123456789") throw new Exception("Invalid mod choices");
    if(options.GetProperty("mods").EnumerateArray().Single(m=>m.GetProperty("id").GetString()=="1212121212121212").GetProperty("name").GetString()!="Disk only" ||
        options.GetProperty("baseline").GetArrayLength()!=1)throw new Exception("Installed mods must be selectable without changing the baseline");
    var launchUrl="/api/mission-launch/"+manualId;
    var submission=new {requestId=Guid.NewGuid(),postToDiscord=false,modSelection=new {standard=true,versionRevision=options.GetProperty("sharedVersions").GetProperty("revision").GetGuid(),versions=new Dictionary<string,string>{{"1212121212121212","1.0.19"}},
        include=new[]{"BC87355FAD000001","66FD25011BDDFB61","1212121212121212"},exclude=new[]{"ABCDEF0123456789"},optional=new[]{"66FD25011BDDFB61"}}};
    var rejected=await testHttp.PostAsJsonAsync(launchUrl,submission);
    if(rejected.StatusCode!=HttpStatusCode.BadRequest)throw new Exception("Accepted a request without CSRF protection");
    var token=await testHttp.GetFromJsonAsync<JsonElement>("/fixture/csrf");
    testHttp.DefaultRequestHeaders.Add("X-CSRF-TOKEN",token.GetProperty("token").GetString());
    var editorUrl="/api/mission-editor/"+manualId;
    var editState=await testHttp.GetFromJsonAsync<MissionEdits.State>(editorUrl);
    var staffEdit=new MissionEdits.Input(editState.Version,JsonSerializer.SerializeToElement(new {era="Modern"}),[],[],[]);
    if((await testHttp.PostAsJsonAsync(editorUrl,staffEdit)).StatusCode!=HttpStatusCode.NoContent ||
        (await testHttp.GetFromJsonAsync<MissionEdits.State>(editorUrl)).Fields.GetProperty("era").GetString()!="Modern")
        throw new Exception("Admin edit failed");
    discordFixture.MemberRole="222222222222222222";
    if((await testHttp.PostAsJsonAsync(editorUrl,staffEdit)).StatusCode!=HttpStatusCode.Forbidden)
        throw new Exception("Revoked Admin role allowed a save");
    Console.WriteLine("Role-restricted mission edits and role revocation passed.");
    var queued=await testHttp.PostAsJsonAsync(launchUrl,submission);
    if(!queued.IsSuccessStatusCode)throw new Exception(await queued.Content.ReadAsStringAsync());
    var claim=await MissionLaunchQueue.Take(db,MissionLaunchQueue.LocalLobby,new(Guid.NewGuid()),default);
    if(claim?.RequestId!=submission.requestId || claim.Manifest.GetProperty("modSelection").GetProperty("versions").GetProperty("1212121212121212").GetString()!="1.0.19" || !claim.Manifest.GetProperty("modSelection").GetProperty("include").Deserialize<string[]>()!.Contains("1212121212121212") || claim.Manifest.GetProperty("modSelection").GetProperty("exclude")[0].GetString()!="ABCDEF0123456789")
        throw new Exception("Wrong worker assignment");
    await MissionLaunchQueue.Finish(db,MissionLaunchQueue.LocalLobby,claim.RequestId,new(claim.ClaimId,"failed","Fixture complete","",null),default);
    Console.WriteLine("Authorized mod menu, CSRF validation, website submission and worker claim passed.");
    async Task<Guid> Save(string path,object data)
    {
        var response=await testHttp.PostAsJsonAsync("/api/mission-launch/"+path,data);
        if(!response.IsSuccessStatusCode)throw new Exception(await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }
    var shared=await Save("packs",new LaunchMods.NewPack("Shared kit",["EEEEEEEEEEEEEEEE","eeeeeeeeeeeeeeee"]));
    var maps=new ManualMissions.Map[]{new("Island","{9999999999999991}Missions/Island.conf"),new("Town","{9999999999999992}Missions/Town.conf")};
    var mode=new ManualMissions.Input("Fixture mode",maps[0].ScenarioId,["AAAAAAAAAAAAAAAA"],"Mode",48,
        new(shared.ToString(),maps,["ABCDEF0123456789"],true,true));
    var modeId=await Save("manual",mode);
    var url="/api/mission-launch/"+modeId;
    var menu=await testHttp.GetFromJsonAsync<JsonElement>(url+"/mods");
    var sharedSettings=menu.GetProperty("sharedVersions");
    if(sharedSettings.GetProperty("pins").GetProperty("1212121212121212").GetString()!="1.0.19" ||
        sharedSettings.GetProperty("revision").GetGuid()!=submission.requestId)
        throw new Exception("Website version missing on a different mission");
    var revision=menu.GetProperty("revision").GetString();
    if(menu.GetProperty("locked")[0].GetString()!=mode.ModIds[0] ||
        menu.GetProperty("packs").GetProperty(shared.ToString()).GetProperty("mods").EnumerateObject().Count()!=1)
        throw new Exception("Missing required mod or duplicated shared pack entry");
    var plan=new LaunchMods(false,["EEEEEEEEEEEEEEEE"],[],[],maps[1].ScenarioId,revision);
    foreach(var invalid in new[]{plan with {Standard=true},plan with {Exclude=mode.ModIds},plan with {Optional=mode.ModIds},
        plan with {ScenarioId=manual.ScenarioId},plan with {Revision="old"}})
        if((await testHttp.PostAsJsonAsync(url,new WebMissionLaunch.Submission(Guid.NewGuid(),ModSelection:invalid))).StatusCode!=HttpStatusCode.BadRequest)
            throw new Exception("Invalid game mode plan accepted");
    foreach(var choice in new LaunchMods[]{null,plan})
    {
        var post=await testHttp.PostAsJsonAsync(url,new WebMissionLaunch.Submission(Guid.NewGuid(),ModSelection:choice));
        if(!post.IsSuccessStatusCode)throw new Exception(await post.Content.ReadAsStringAsync());
        var job=await MissionLaunchQueue.Take(db,MissionLaunchQueue.LocalLobby,new(Guid.NewGuid()),default);
        if(job.Manifest.GetProperty("scenario").GetString()!=maps[choice==null?0:1].ScenarioId ||
            job.Manifest.GetProperty("modSelection").GetProperty("include")[0].GetString()!="EEEEEEEEEEEEEEEE" ||
            job.Manifest.GetProperty("metadata").GetProperty("profile").GetProperty("playerLimit").GetInt32()!=48)
            throw new Exception("Invalid game mode assignment");
        await MissionLaunchQueue.Finish(db,MissionLaunchQueue.LocalLobby,job.RequestId,new(job.ClaimId,"failed","Fixture complete","",null),default);
    }
    var nextOperator = "website:" + Guid.NewGuid();
    var nextRequest = new MissionSelection.Launch(Guid.NewGuid(),manualId,nextOperator);
    var inherited = new LaunchMods(false,["1212121212121212"],[],[]);
    await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,nextRequest,default,true,modSelection:inherited);
    var nextJob=await MissionLaunchQueue.Take(db,MissionLaunchQueue.LocalLobby,new(Guid.NewGuid()),default);
    if(nextJob!.Manifest.GetProperty("modSelection").GetProperty("versions").GetProperty("1212121212121212").GetString()!="1.0.19")
        throw new Exception("Second operator failed to inherit a version");
    await MissionLaunchQueue.Finish(db,MissionLaunchQueue.LocalLobby,nextJob.RequestId,new(nextJob.ClaimId,"failed","Fixture complete","",null),default);
    var unrelated = new LaunchMods(false,[],[],[],VersionRevision:submission.requestId);
    await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,nextRequest with {RequestId=Guid.NewGuid()},default,true,modSelection:unrelated);
    var retained = (await testHttp.GetFromJsonAsync<JsonElement>(url+"/mods")).GetProperty("sharedVersions");
    if(retained.GetProperty("pins").GetProperty("1212121212121212").GetString()!="1.0.19" ||
        retained.GetProperty("revision").GetGuid()!=submission.requestId)
        throw new Exception("Unrelated launch erased shared pins or invalidated the revision");
    var latest = inherited with {VersionRevision=submission.requestId};
    var clear = nextRequest with {RequestId=Guid.NewGuid()};
    await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,clear,default,true,modSelection:latest);
    await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,clear,default,true,modSelection:latest);
    var cleared=await testHttp.GetFromJsonAsync<JsonElement>(endpoint);
    if(cleared.GetProperty("sharedVersions").GetProperty("pins").EnumerateObject().Any())
        throw new Exception("Clearing a version was not shared");
    try {
        await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,nextRequest with {RequestId=Guid.NewGuid()},default,true,modSelection:latest);
        throw new Exception("Accepted stale version settings");
    } catch(ArgumentException ex) when(ex.Message.Contains("Another operator")) {}
    Console.WriteLine("Shared versions, second operator, clear, replay and stale launch passed.");
    var change=mode with {EditId=modeId,Revision=revision,MaxPlayers=24};
    if(await Save("manual",change)!=modeId ||
        (await testHttp.PostAsJsonAsync("/api/mission-launch/manual",change)).StatusCode!=HttpStatusCode.BadRequest)
        throw new Exception("Stale profile update accepted");
    Console.WriteLine("Shared packs, multi-map profiles, compatibility, versioning and protected roots passed.");
    await web.StopAsync();
}
var customRequest=new MissionSelection.Launch(Guid.NewGuid(),manualId,"fixture");
var selection=new LaunchMods(true,["BC87355FAD000001","66FD25011BDDFB61"],["ABCDEF0123456789"],["66FD25011BDDFB61"]);
await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,customRequest,default,true,modSelection:selection);
await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,customRequest,default,true,modSelection:selection);
try {
    await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,customRequest,default,true,modSelection:selection with {Standard=false});
    throw new Exception("Replayed request changed mods");
} catch(InvalidOperationException e) when(e.Message=="Request identity conflict") {}
await using(var check=db.CreateCommand("SELECT manifest->'modSelection' FROM gc.mission_launch_requests WHERE request_id=$1")){
    check.Parameters.AddWithValue(customRequest.RequestId);
    var choice=JsonSerializer.Deserialize<JsonElement>((string)(await check.ExecuteScalarAsync())!);
    if(!choice.GetProperty("standard").GetBoolean() || choice.GetProperty("include").GetArrayLength()!=2 ||
        choice.GetProperty("optional")[0].GetString()!="66FD25011BDDFB61" || choice.GetProperty("exclude")[0].GetString()!="ABCDEF0123456789")
        throw new Exception("Selection did not survive queue serialization");
}
foreach(var bad in new[]{selection with {Versions=new() {["BC87355FAD000001"]="latest"}},
    selection with {Versions=new() {["ABCDEF0123456789"]="1.0.19"}},
    selection with {Include=["not-a-guid"]},selection with {Exclude=["BC87355FAD000001"]},
    selection with {Exclude=["6579047172DCEBB4"]},selection with {Optional=["FF00000000000000"]}}){
    try{
        await MissionSelection.QueueStatus(db,MissionLaunchQueue.LocalLobby,new(Guid.NewGuid(),Guid.Parse("16f0f387-1caf-4591-a22b-c176a53e2747"),"fixture"),default,true,modSelection:bad);
        throw new Exception("Invalid override accepted");
    }catch(ArgumentException){}
}
Console.WriteLine("Launch mod selection and retry checks passed.");
Console.WriteLine("Manual entry validation, catalog reads, training and third-party launch plans passed.");

await MissionHistoryChecks.Run(db);
await CatalogSyncChecks.Run(db);

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class WorkshopFixture : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        if(request.RequestUri.AbsolutePath!="/ABCDABCDABCDABCD")throw new Exception("Unexpected Workshop address");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("""
            <script id="__NEXT_DATA__" type="application/json">{"props":{"pageProps":{"asset":{"id":"ABCDABCDABCDABCD","name":"Example","scenarios":[{"name":"Town","gameId":"{0123456789ABCDEF}Missions/Town.conf"}]}}}}</script>
            """)});
    }
}
