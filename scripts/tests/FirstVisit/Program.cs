using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GC.Infrastructure;
using GC.Web;
using Npgsql;

var settings = new NpgsqlConnectionStringBuilder(args.Single());
if (settings.Host != "127.0.0.1" || settings.Database != "gc_first_visit_test")
    throw new ArgumentException("Use an empty disposable gc_first_visit_test database on loopback.");
await using var db = Database.Open(settings.ConnectionString);
await Database.Migrate(db);
var server = Guid.NewGuid();
var historical = Guid.NewGuid();
var current = Guid.NewGuid();
var veteran = Guid.NewGuid();
async Task Exec(string sql, params object[] values)
{
    await using var cmd = db.CreateCommand(sql);
    foreach (var value in values) cmd.Parameters.AddWithValue(value);
    await cmd.ExecuteNonQueryAsync();
}
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
var secret = Guid.NewGuid().ToString("N");
builder.Configuration["GameControl:ApiKey"] = secret;
builder.Configuration["Ingest:ServerId"] = server.ToString();
builder.Services.AddSingleton(db);
builder.Services.AddSingleton<DiscordRoleGateway>();
foreach (var name in new[] { "GameChat", "CatalogBrowseCache", "MissionMods", "AccountRoles", "DiscordDeveloperAccess" })
    builder.Services.AddSingleton(typeof(Integrations).Assembly.GetType("GC.Web." + name,true)!, _ => throw new NotSupportedException());
await using var app = builder.Build();
Integrations.Map(app);
await app.StartAsync();
using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
string Path(Guid id) => $"/api/v1/players/{id}/first-visit";
async Task<bool> Visit(Guid id, Guid visit, Guid? mission)
{
    using var response = await http.PostAsJsonAsync(Path(id), new { visitId = visit, missionId = mission });
    response.EnsureSuccessStatusCode();
    var json = await response.Content.ReadFromJsonAsync<JsonElement>();
    if (json.EnumerateObject().Count()!=2 || json.GetProperty("visitId").GetGuid()!=visit)
        throw new Exception("Wrong first-visit response");
    return json.GetProperty("firstVisit").GetBoolean();
}
static void Check(bool valid, string test) { if (!valid) throw new Exception(test); }
var newId = Guid.NewGuid();
var firstId = Guid.NewGuid();
using var denied = await http.PostAsJsonAsync(Path(newId),new {visitId=firstId});
Check(denied.StatusCode == HttpStatusCode.Unauthorized,"bearer authentication");
const string steamRoute="/api/v1/players/moderation/steam";
Check((await http.PostAsJsonAsync(steamRoute,new[]{veteran})).StatusCode==HttpStatusCode.Unauthorized,"private moderation data");
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",secret);
await Exec("""
    INSERT INTO gc.game_identity_observations(identity,steam_id,server_id,mission_id,from_game_server)
    VALUES($1,'76561198000000001',$2,$3,true),($4,'76561198000000002',$2,$3,false),
          ($5,'76561198000000003',gen_random_uuid(),$3,true)
    """,veteran,server,historical,newId,current);
async Task<string[]> ReadSteam()
{
    using var response=await http.PostAsJsonAsync(steamRoute,new[]{newId,veteran,current});
    response.EnsureSuccessStatusCode();
    Check(response.Headers.CacheControl?.NoStore==true,"private response");
    return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("steamIds").Deserialize<string[]>()!;
}
Check(await ReadSteam() is ["","76561198000000001",""],"server-only verified Steam history");
await Exec("INSERT INTO gc.game_identity_observations(identity,steam_id,server_id,mission_id,from_game_server) VALUES($1,'76561198000000004',$2,$3,true)",veteran,server,historical);
Check(await ReadSteam() is ["","",""],"conflicting identities");
Check((await http.PostAsJsonAsync(steamRoute,Enumerable.Repeat(veteran,11))).StatusCode==HttpStatusCode.BadRequest,"page limit");
Console.WriteLine("Private moderation history, server scope, conflicts and page limit passed.");
using var invalid = await http.PostAsJsonAsync(Path(newId),new { visitId=Guid.Empty });
Check(invalid.StatusCode == HttpStatusCode.BadRequest,"invalid visit");
var unknown = Guid.NewGuid();
Check(!await Visit(unknown,firstId,current),"unknown server history");
await Exec("""
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    VALUES($1,$2,'stats',1,'{}','',1,true,true,0)
    """,server,historical);
const string player = """
    INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters)
    VALUES($1,$2,1,$3,'test',json_build_object('playSeconds',$4::numeric)::text)
    """;
await Exec(player,server,historical,veteran.ToString().ToUpperInvariant(),901);
await Exec(ReportedFixtures.Posted(server));
Check(!await Visit(veteran,firstId,current),"veteran with uppercase identity");
Check(await Visit(newId,firstId,current),"new player");
await Exec("""
    INSERT INTO gc.session_events VALUES($1,$2,1,0,'joined',$3,'','{}'),($1,$2,2,3,'left',$3,'','{}')
    """,server,current,newId.ToString());
Check(await Visit(newId,Guid.NewGuid(),current),"reconnect after leaving before play");
await Exec(player,server,historical,newId.ToString(),600);
Check(await Visit(newId,Guid.NewGuid(),null),"ten minutes and no mission id");
await Exec("""
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    VALUES($1,$2,'stats',1,'{}','',2,false,false,0)
    """,server,current);
await Exec(player,server,current,newId.ToString(),299.99m);
var results = await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Visit(newId,Guid.NewGuid(),current)));
Check(results.All(x=>x) && await Visit(newId,firstId,current),"concurrent reconnects and retries below threshold");
await Exec("""
    UPDATE gc.mission_players SET counters='{"playSeconds":300}' WHERE server_id=$1 AND mission_id=$2
    """,server,current);
Check(await Visit(newId,Guid.NewGuid(),current),"Unverified mission counted for tutorial time");
await Exec(ReportedFixtures.Posted(server));
Check(!await Visit(newId,Guid.NewGuid(),current),"exactly 15 minutes including live mission");
Check(!await Visit(newId,Guid.NewGuid(),Guid.NewGuid()),"next mission after 15 minutes");
var otherServer=Guid.NewGuid();
app.Configuration["Ingest:ServerId"]=otherServer.ToString();
await Exec("""
    INSERT INTO gc.mission_batches SELECT $1,mission_id,stream,revision,header,world,started_at,finished,source_complete,
        dropped_records,first_sequence,last_sequence,first_seconds,last_seconds
    FROM gc.mission_batches WHERE server_id=$2 AND mission_id=$3
    """,otherServer,server,historical);
await Exec(player,otherServer,historical,Guid.NewGuid().ToString(),10);
await Exec(ReportedFixtures.Posted(otherServer));
Check(await Visit(veteran,Guid.NewGuid(),current),"server-scoped decisions");
app.Configuration["Ingest:ServerId"]="";
using var unconfigured=await http.PostAsJsonAsync(Path(Guid.NewGuid()),new {visitId=Guid.NewGuid()});
Check(unconfigured.StatusCode==HttpStatusCode.ServiceUnavailable,"unconfigured history server");
await Exec("INSERT INTO gc.game_host_status(checked_at,process_started_at,server_id) VALUES(now(),now(),$1)",server);
Check(!await Visit(veteran,firstId,current) && await Visit(unknown,firstId,current),"live profile history");
app.Configuration["Ingest:ServerId"]=otherServer.ToString();
Check(await Visit(veteran,firstId,current),"explicit history takes precedence");
async Task Unavailable(string setting="")
{
    app.Configuration["Ingest:ServerId"]=setting;
    using var response=await http.PostAsJsonAsync(Path(unknown),new {visitId=firstId,missionId=current});
    Check(response.StatusCode==HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter!=null,"unsafe history source");
}
await Unavailable("bad-id");
await Unavailable(Guid.Empty.ToString());
await Exec("UPDATE gc.game_host_status SET checked_at=now()-interval '1 minute'");
await Unavailable();
await Exec("UPDATE gc.game_host_status SET checked_at=now(),process_started_at=null");
await Unavailable();
await Exec("UPDATE gc.game_host_status SET process_started_at=now(),server_id=null");
await Unavailable();
await app.StopAsync();
Console.WriteLine("First-visit HTTP, history, concurrency, replay and server isolation checks passed.");
