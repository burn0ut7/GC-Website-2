using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.RateLimiting;
using System.Reflection;
using GC.Infrastructure;
using GC.Web;
using Microsoft.Extensions.Logging.Abstractions;

// Run against an empty disposable local database only.
var connection = new Npgsql.NpgsqlConnectionStringBuilder(args.Single());
if (connection.Host != "127.0.0.1" || connection.Database != "gc_role_test") throw new ArgumentException();
await using var db = Database.Open(connection.ConnectionString);
async Task Sql(string sql) { await using var command = db.CreateCommand(sql); await command.ExecuteNonQueryAsync(); }
await Sql("CREATE SCHEMA gc");
await Database.Migrate(db);
await Sql("""
    INSERT INTO gc.users SELECT gen_random_uuid();
    INSERT INTO gc.account_preferences(user_id) SELECT id FROM gc.users;
    INSERT INTO gc.external_identities SELECT 'steam','76561198000000001',id,'test',now() FROM gc.users;
    INSERT INTO gc.external_identities SELECT 'discord','42',id,'test',now() FROM gc.users;
    INSERT INTO gc.game_identity_observations(identity,steam_id,server_id,mission_id)
    VALUES ('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','76561198000000001',gen_random_uuid(),gen_random_uuid());
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,mission_id,'history',1,
    '{"hostKind":"dedicated","observedSeconds":80000,"phases":[{"phase":"BRIEFING","sessionSeconds":0},{"phase":"GAME","sessionSeconds":200},{"phase":"POSTGAME","sessionSeconds":73200}]}',
    'map',floor(extract(epoch FROM now()))-90000,true,true,0 FROM gc.game_identity_observations;
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    SELECT server_id,mission_id,'stats',1,
    '{"durationSeconds":79000,"playtimeBasis":"connectedDuringGame","population":[{"fromSeconds":0,"players":3},{"fromSeconds":1000,"players":2},{"fromSeconds":2000,"players":4}]}',
    'map',started_at+100,true,true,0 FROM gc.mission_batches;
    INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details)
    SELECT server_id,mission_id,1,identity::text,'test','{"playSeconds":79000,"kills":2,"aiKills":3,"shots":14,"leaderMissions":1}',
    '{"assignments":[{"fromSeconds":0,"untilSeconds":5000},{"fromSeconds":4000,"untilSeconds":79000}]}'
    FROM gc.game_identity_observations;
    """);
await using(var held=db.CreateCommand("SELECT count(*) FROM gc.eligible_play"))
    if((long)(await held.ExecuteScalarAsync())! !=0)throw new Exception("Unverified session yielded role credit");
await Sql(ReportedFixtures.Posted());
var fake = new Fake();
var config = new ConfigurationManager { ["Discord:GuildId"]="1", ["Discord:BotToken"]="mock" };
var service = new PlaytimeRoles(config,new EmptyServices(),fake,NullLogger<PlaytimeRoles>.Instance);
var method = typeof(PlaytimeRoles).GetMethod("Reconcile",BindingFlags.NonPublic|BindingFlags.Instance)!;
using var client = fake.CreateClient("");
async Task Check(params string[] writes)
{
    fake.Writes.Clear();
    var report = await (Task<PlaytimeRoles.Report>)method.Invoke(service,[db,client,"1",CancellationToken.None])!;
    if(report.Status!="ready" || !fake.Writes.Order().SequenceEqual(writes.Order()))
        throw new Exception($"{report} writes {string.Join(',',fake.Writes)}");
}
await Sql("UPDATE gc.mission_batches SET header=replace(header,'73200','73199') WHERE stream='history'");
await Check("POST roles");
async Task<Participation.Player> Profile(string status, long? from=null, long? to=null)
{
    var page = await Participation.Read(db,"1","10",null,from,to,"tes",status,"eligibleSeconds",false,0,50,default);
    if(page.Total!=1 || page.Players.Single().Status!=status) throw new Exception($"Expected {status}");
    var directory=page.Players.Single();
    var own=await Participation.Read(db,"1","10",directory.Identity.ToUpperInvariant(),from,to,"",null,null,false,0,50,default);
    if(own.Players.Single() with { Identity=directory.Identity } != directory)
        throw new Exception("Single-player participation disagreed with directory");
    return directory;
}
if ((await Profile("New Guy")).EligibleSeconds!=71999) throw new Exception("Unexpected pre-promotion hours");
await Sql("UPDATE gc.mission_batches SET header=replace(header,'73199','73200') WHERE stream='history'");
fake.DenyMember=true;
fake.Writes.Clear();
var denied=await (Task<PlaytimeRoles.Report>)method.Invoke(service,[db,client,"1",CancellationToken.None])!;
if(denied.Status!="member_forbidden" || !fake.Writes.SequenceEqual(["PUT members/42/roles/10"]))
    throw new Exception("Failed Member grant must block Voter");
fake.DenyMember=false;
await Check("PUT members/42/roles/10","PUT members/42/roles/20");
var voter=await Profile("Voter");
if(voter.LifetimeEligible!=72000 || voter.VotingSeconds!=78000 || voter.PlaySeconds!=79000 || voter.Sessions!=1) throw new Exception(voter.ToString());
await Sql("UPDATE gc.mission_launch_requests SET aar_status=NULL,aar_message=NULL");
await Check("DELETE members/42/roles/20");
await using(var held=db.CreateCommand("SELECT count(*) FROM gc.eligible_play"))
    if((long)(await held.ExecuteScalarAsync())! !=0)throw new Exception("Quiet session yielded Member or Voter time");
await Sql("UPDATE gc.mission_launch_requests SET aar_status='posted',aar_message='123'");
await Check("PUT members/42/roles/20");
await using(var start=db.CreateCommand("SELECT started_at FROM gc.mission_batches WHERE stream='stats'"))
{
    var at=(long)(await start.ExecuteScalarAsync())!;
    var period=await Profile("Voter",at+500,at+2500);
    if(period.PlaySeconds!=2000 || period.EligibleSeconds!=1000 || period.VotingSeconds!=78000)
        throw new Exception(period.ToString());
}
// Neither stream may fall back to a superseded revision when the latest
// checkpoint is incomplete, even if the other stream is unchanged.
foreach(var stream in new[]{"history","stats"})
{
    await Sql($"""
        INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
        SELECT server_id,mission_id,stream,2,header,world,started_at,true,false,0
        FROM gc.mission_batches WHERE stream='{stream}' AND revision=1
        """);
    var incomplete=await Profile("Voter");
    if(incomplete.LifetimeEligible!=0 || incomplete.VotingSeconds!=0)
        throw new Exception("Credited an incomplete "+stream+" checkpoint");
    await Sql($"DELETE FROM gc.mission_batches WHERE stream='{stream}' AND revision=2");
}
await Check();
fake.Assigned.Remove("10"); // Explicit later moderation is respected.
await Check("DELETE members/42/roles/20");
await Profile("New Guy");
await Check();
fake.Assigned.Add("10");
await Check("PUT members/42/roles/20");
await Sql("UPDATE gc.mission_batches SET started_at=started_at-30*86400");
await Check("DELETE members/42/roles/20");
await Profile("Member");
await Sql("UPDATE gc.mission_batches SET started_at=started_at+30*86400; DELETE FROM gc.playtime_awards");
fake.Assigned.Add("10");
await Check("PUT members/42/roles/20");
await Sql("DELETE FROM gc.external_identities WHERE provider='steam'");
await Check("DELETE members/42/roles/20");
await Sql("""
    INSERT INTO gc.external_identities SELECT 'steam','76561198000000001',id,'test',now() FROM gc.users;
    UPDATE gc.mission_batches SET header=replace(header,'73200','10000') WHERE stream='history';
    UPDATE gc.mission_players SET details='{"assignments":[{"fromSeconds":0,"untilSeconds":11800}]}';
    """);
await Check("PUT members/42/roles/20");
// 100 seconds briefing + 8800 gameplay + 1900 post-game, excluding the two-player interval.
if (await Profile("Voter") is not {VotingSeconds:10800, LifetimeEligible:8800})
    throw new Exception("Incorrect phase credit at the Voter threshold");
var verifyTime=typeof(PlayerProfileRoutes).Assembly.GetType("GC.Web.SiteOperations")!
    .GetMethod("CheckPlayerStatus",BindingFlags.NonPublic|BindingFlags.Static)!;
var timeResult=await (Task<IResult>)verifyTime.Invoke(null,["voter-time",db,null,config,default(CancellationToken)])!;
if (!JsonSerializer.SerializeToElement(((IValueHttpResult)timeResult).Value).GetProperty("verified").GetBoolean())
    throw new Exception("Voter time verification failed");
await Sql("UPDATE gc.mission_players SET details='{\"assignments\":[{\"fromSeconds\":0,\"untilSeconds\":11799}]}'");
await Check("DELETE members/42/roles/20");
await Sql("UPDATE gc.mission_batches SET header=replace(header,'BRIEFING','SLOTTING') WHERE stream='history'");
if ((await Profile("Member")).VotingSeconds!=10699) throw new Exception("Slotting counted as briefing");
await Sql("UPDATE gc.mission_players SET details='{\"assignments\":[{\"fromSeconds\":2000,\"untilSeconds\":12801}]}'; UPDATE gc.mission_batches SET started_at=floor(extract(epoch FROM now()))-30*86400-2010");
await Check();
Console.WriteLine("Passed match, population, overlaps, thresholds, expiry, existing roles and unlink tests.");

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.Services.AddSingleton(db);
builder.Services.AddSingleton<IConfiguration>(config);
builder.Services.AddSingleton<IHttpClientFactory>(fake);
builder.Services.AddSingleton<DiscordRoleGateway>();
builder.Services.AddSingleton<AccountRoles>();
builder.Services.AddSingleton<DiscordDeveloperAccess>();
builder.Services.AddRateLimiter(o => {
    o.AddConcurrencyLimiter("game-admin",l => l.PermitLimit=2);
    o.AddConcurrencyLimiter("game-admin-changes",l => l.PermitLimit=8);
});
config["GameAdmin:DiscordRoleId"]="99";
await using var app=builder.Build();
app.Urls.Add("http://127.0.0.1:0");
app.UseRateLimiter();
typeof(PlaytimeRoles).Assembly.GetType("GC.Web.GameAdminAccess")!.GetMethod("Map")!
    .Invoke(null,[app,(Func<HttpContext,IResult?>)(ctx=>ctx.Request.Headers.ContainsKey("Deny") ? Results.Unauthorized() : null)]);
typeof(PlayerProfileRoutes).GetMethod("MapReads",BindingFlags.Static|BindingFlags.NonPublic)!
    .Invoke(null,[app.MapGroup("/test-directory"),true]);
typeof(PlayerProfileRoutes).GetMethod("MapReads",BindingFlags.Static|BindingFlags.NonPublic)!
    .Invoke(null,[app.MapGroup("/test-profile"),false]);
await app.StartAsync();
using var http=new HttpClient { BaseAddress=new Uri(app.Urls.Single()) };
await Sql("UPDATE gc.discord_member_roles SET role_ids='{}', observed_at=now()-interval '1 day'");
var reads=fake.MemberReads;
var cold=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players");
if(cold?.Players.Single().Status!="Unknown" || fake.MemberReads!=reads)
    throw new Exception("Cold directory must not fan out into membership calls");
var refreshed=await app.Services.GetRequiredService<AccountRoles>().Read(db,"42",default,true);
if(refreshed.Status!="ok" || fake.MemberReads!=reads+1)throw new Exception("Explicit refresh did not restore membership");
Task Reconcile() => DiscordMemberRoles.SaveMany(db,"1",[new("42",true,fake.Assigned.Order().ToArray(),null,"test")],
    DateTime.UtcNow,default);
var directory=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players?status=Member&direction=asc&sort=votingSeconds");
if(directory?.Players.Single() is not {Status:"Member",Kills:5,Shots:14,LeaderMissions:1} || directory.PlayerCount!=1)throw new Exception("Filter failed");
if((await http.GetAsync("/test-profile/participation")).StatusCode!=HttpStatusCode.BadRequest ||
   (await http.GetAsync("/test-directory/participation?since=100&before=1")).StatusCode!=HttpStatusCode.BadRequest)
    throw new Exception("Invalid profile or dates accepted");
var profile=await http.GetFromJsonAsync<Participation.Page>("/test-profile/participation?identity=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
if(profile?.Players.Single().Status!="Member")throw new Exception("Profile status failed");
foreach(var page in new[]{directory,profile})
    if(page.RoleColors is not {} colors || colors["Member"]!=255 || colors["Voter"]!=0x9B59B6 ||
        colors["New Guy"]!=0xF1C40F || colors["Arma GM"]!=0x00A7BC)
        throw new Exception("Missing Discord colors for current or upcoming roles");
if(fake.MemberReads!=reads+1)throw new Exception("Directory and profile did not share the refresh");
fake.Assigned.Add("20");
await Reconcile();
var voted=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players?search=tes");
if(voted?.Players.Single().Status!="Voter")throw new Exception("Stale Member did not become Voter");
fake.Assigned.Add("40");
await Reconcile();
var gm=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players?status=Arma%20GM&sort=status");
if(gm?.Players.Single() is not {Status:"Arma GM",StatusColor:0x00A7BC})throw new Exception("GM filter or Discord color failed");
var gmProfile=await http.GetFromJsonAsync<Participation.Page>("/test-profile/participation?identity=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
if(gmProfile?.Players.Single() is not {Status:"Arma GM",StatusColor:0x00A7BC})throw new Exception("GM profile failed");
if((await http.GetFromJsonAsync<Participation.Page>("/test-directory/players?status=Voter"))?.Total!=0)
    throw new Exception("GM also appeared as Voter");
var verifyGm=typeof(PlayerProfileRoutes).Assembly.GetType("GC.Web.SiteOperations")!
    .GetMethod("CheckPlayerStatus",BindingFlags.NonPublic|BindingFlags.Static)!;
var gmResult=await (Task<IResult>)verifyGm.Invoke(null,["arma-gm",db,app.Services.GetRequiredService<AccountRoles>(),config,default(CancellationToken)])!;
var gmCheck=JsonSerializer.SerializeToElement(((IValueHttpResult)gmResult).Value);
if(!gmCheck.GetProperty("verified").GetBoolean() || gmCheck.GetProperty("color").GetString()!="00A7BC")
    throw new Exception(gmCheck.ToString());
fake.Assigned.Remove("40");
fake.Assigned.Remove("10");
await Reconcile();
var assignedOnly=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players?status=Voter&before=1");
if(assignedOnly?.Players.Single() is not {Status:"Voter", PlaySeconds:0})
    throw new Exception("Discord badge changed with playtime or inferred role eligibility");
fake.Assigned.Add("10");
fake.Assigned.Remove("20");
fake.Status=HttpStatusCode.ServiceUnavailable;
await Sql("UPDATE gc.discord_member_roles SET member=false, role_ids='{}', observed_at=now()-interval '1 day'");
var outage=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players");
if(outage?.Players.Single().Status!="Unknown")throw new Exception("Discord outage reused stale classification");
fake.Status=HttpStatusCode.OK;
await Sql("DELETE FROM gc.discord_member_roles");
var beforeRestore=fake.MemberReads;
await Reconcile();
var restored=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players");
if(restored?.Players.Single().Status!="Member" || fake.MemberReads!=beforeRestore)throw new Exception("Missing role snapshot not recovered");
var check=typeof(PlayerProfileRoutes).Assembly.GetType("GC.Web.SiteOperations")!
    .GetMethod("CheckPlayerStatus",BindingFlags.NonPublic|BindingFlags.Static)!;
var hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("test"u8));
var result=await (Task<IResult>)check.Invoke(null,[hash,db,app.Services.GetRequiredService<AccountRoles>(),config,default(CancellationToken)])!;
var verified=JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value);
if(!verified.GetProperty("verified").GetBoolean() || verified.GetProperty("status").GetString()!="Member")
    throw new Exception("Live status comparison failed");
await Sql("DELETE FROM gc.external_identities WHERE provider='discord'");
var unlinked=await http.GetFromJsonAsync<Participation.Page>("/test-directory/players?status=New%20Guy");
if(unlinked?.Players.Single() is not {Linked:false,Status:"New Guy"})
    throw new Exception("Unlinked player inherited cached Discord roles");
async Task CheckLink(string reason)
{
    var response=await (Task<IResult>)check.Invoke(null,[hash,db,app.Services.GetRequiredService<AccountRoles>(),config,default(CancellationToken)])!;
    var state=JsonSerializer.SerializeToElement(((IValueHttpResult)response).Value);
    if(!state.GetProperty("verified").GetBoolean() || state.GetProperty("reason").GetString()!=reason)
        throw new Exception(state.ToString());
}
await CheckLink("discord_not_linked");
await Sql("DELETE FROM gc.external_identities WHERE provider='steam'");
await CheckLink("steam_not_linked");
await Sql("INSERT INTO gc.game_identity_observations SELECT identity,'76561198000000002',server_id,mission_id,now(),now() FROM gc.game_identity_observations");
await CheckLink("conflict");
await Sql("DELETE FROM gc.game_identity_observations");
await CheckLink("awaiting_server");
await Sql("INSERT INTO gc.external_identities SELECT 'steam','76561198000000001',id,'test',now() FROM gc.users");
await Sql("INSERT INTO gc.external_identities SELECT 'discord','42',id,'test',now() FROM gc.users");
Console.WriteLine("Passed participation status, period and directory endpoint checks.");
async Task Badge(string steam,bool allowed,bool? expected)
{
    var result=await http.GetFromJsonAsync<JsonElement>($"/api/v1/players/steam/{steam}/game-admin");
    if ((expected == true && result.GetProperty("newGuyColor").GetInt32()!=0xF1C40F) ||
        (expected != true && result.TryGetProperty("newGuyColor",out _))) throw new Exception(result.ToString());
    if(result.GetProperty("allowed").GetBoolean()!=allowed ||
        (result.TryGetProperty("newGuy",out var flag) ? flag.GetBoolean() : (bool?)null)!=expected)
        throw new Exception(result.ToString());
}
const string linked="76561198000000001";
await Badge("76561198000000002",false,true);
fake.Assigned.Add("30");
await Badge(linked,true,false);
fake.Assigned.Remove("30");
fake.Assigned.Remove("10");
await Badge(linked,true,true);
fake.Assigned.Clear();
await Badge(linked,false,true);
fake.Status=HttpStatusCode.NotFound;
await Badge(linked,false,true);
fake.Status=HttpStatusCode.ServiceUnavailable;
await Badge(linked,false,null);
const string changesPath="/api/v1/players/game-admin/changes";
const string watchPath=$"/api/v1/players/steam/{linked}/game-admin?watch=1";
if ((await http.GetAsync(watchPath)).StatusCode!=HttpStatusCode.ServiceUnavailable)
    throw new Exception("Discord failure returned an authoritative decision");
fake.Status=HttpStatusCode.OK;
var gateway=app.Services.GetRequiredService<DiscordRoleGateway>();
var changes=typeof(DiscordRoleGateway).GetProperty("Changes",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(gateway)!;
void Change(string? steam) => changes.GetType().GetMethod("Invalidate")!.Invoke(changes,[steam]);
void MemberChange(string subject,params string[] ids) => changes.GetType().GetMethod("MemberChanged")!
    .Invoke(changes,[subject,ids.ToHashSet()]);
async Task<Guid> Watch(string path) => (await http.GetFromJsonAsync<JsonElement>(path)).GetProperty("watch").GetGuid();
async Task<Guid[]> WaitForChange(params Guid[] watches)
{
    var body=JsonContent.Create(new { watches });
    using var response=await http.PostAsync(changesPath,body);
    response.EnsureSuccessStatusCode();
    return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("changed").Deserialize<Guid[]>()!;
}
http.DefaultRequestHeaders.Add("Deny","1");
if ((await http.PostAsync(changesPath,null)).StatusCode!=HttpStatusCode.Unauthorized ||
    (await http.GetAsync(watchPath)).StatusCode!=HttpStatusCode.Unauthorized) throw new Exception("Unauthorized");
http.DefaultRequestHeaders.Remove("Deny");
if ((await http.PostAsync(changesPath,new StringContent("{}",System.Text.Encoding.UTF8,"application/json"))).StatusCode!=HttpStatusCode.BadRequest)
    throw new Exception("Malformed watch accepted");
var first=await Watch(watchPath);
var second=await Watch(watchPath.Replace(linked,"76561198000000002"));
var baseline=fake.MemberReads;
var waiting=WaitForChange(first,second);
await Task.Delay(100);
MemberChange("123","99");
MemberChange("42","77");
await Task.Delay(100);
if (waiting.IsCompleted) throw new Exception("Unrelated update woke server");
MemberChange("42","99");
if (!(await waiting.WaitAsync(TimeSpan.FromSeconds(2))).SequenceEqual([first])) throw new Exception("Discord change");
if (!(await WaitForChange(first,second)).SequenceEqual([first])) throw new Exception("Missed event between waits");
Change("76561198000000002");
if (!(await WaitForChange(second)).SequenceEqual([second])) throw new Exception("Steam change");
if (fake.MemberReads!=baseline) throw new Exception("Notification read Discord");
var member=await Watch(watchPath);
MemberChange("42","10");
if ((await WaitForChange(member)).Single()!=member) throw new Exception("Member update");
var valid=await Watch(watchPath);
if ((await WaitForChange(valid)).Length!=0) throw new Exception("Idle notification");
Change(null);
if (!(await WaitForChange(valid)).SequenceEqual([valid])) throw new Exception("Reconnect");
Console.WriteLine("Passed access authorization, outage, idle wait, Discord, Steam and reconnect checks.");
await app.StopAsync();
Console.WriteLine("Passed linked, unlinked, Member, no roles, absent guild member, admin and outage checks.");

class EmptyServices : IServiceProvider { public object? GetService(Type type) => null; }

class Fake : HttpMessageHandler, IHttpClientFactory
{
    public int MemberReads;
    public List<string> Writes = [];
    public HashSet<string> Assigned = ["99"];
    public HttpStatusCode Status=HttpStatusCode.OK;
    public bool DenyMember;
    bool created;
    public HttpClient CreateClient(string name) => new(this,false){BaseAddress=new Uri("https://example.invalid/")};
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var path=request.RequestUri!.AbsolutePath.Replace("/api/v10/guilds/1/","").TrimStart('/');
        if (Status!=HttpStatusCode.OK) return new(Status){Content=JsonContent.Create(new {code=10007})};
        HttpResponseMessage Json(object value) => new(HttpStatusCode.OK){Content=JsonContent.Create(value)};
        if(request.Method==HttpMethod.Get && path=="roles")
        {
            var roles=new List<object>{new {id="10",name="Member",position=1,managed=false,color=255}};
            roles.Add(new {id="30",name="New Guy",position=3,managed=false,color=0xF1C40F});
            roles.Add(new {id="40",name="Arma GM",position=4,managed=false,color=0x00A7BC});
            if(created)roles.Add(new {id="20",name="Voter",position=1,managed=false,color=0x9B59B6});
            return Json(roles);
        }
        if(request.Method==HttpMethod.Get && path=="members/42")
        {
            MemberReads++;
            return Json(new {user=new {id="42",username="test"},roles=Assigned});
        }
        Writes.Add($"{request.Method} {path}");
        if(request.Method==HttpMethod.Post && path=="roles" && !created)
        {
            var role=await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            if(role.GetProperty("permissions").GetString()!="0" || role.GetProperty("color").GetInt32()!=0x9B59B6)throw new Exception();
            created=true;
            return Json(new {id="20"});
        }
        var id=path.Split('/').Last();
        if(DenyMember && id=="10")return new(HttpStatusCode.Forbidden);
        if(request.Method==HttpMethod.Put)Assigned.Add(id);
        else if(request.Method==HttpMethod.Delete && id=="20")Assigned.Remove(id);
        else throw new Exception();
        return new(HttpStatusCode.NoContent);
    }
}
