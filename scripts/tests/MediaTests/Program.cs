using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using GC.Infrastructure;
using GC.Web;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

static void Check(bool condition,string message)
{
    if (!condition) throw new Exception(message);
}

var settings=new NpgsqlConnectionStringBuilder(args.Single());
if (settings.Host!="127.0.0.1" || settings.Database is null || !settings.Database.StartsWith("gc_media_test_") ||
    !Guid.TryParseExact(settings.Database["gc_media_test_".Length..],"N",out _)) throw new ArgumentException("Fresh local test database required");
await using var admin=Database.Open(settings.ConnectionString);
async Task Sql(string sql)
{
    await using var q=admin.CreateCommand(sql);
    await q.ExecuteNonQueryAsync();
}
await Sql("CREATE SCHEMA gc");
await Database.Migrate(admin);
await Database.Migrate(admin);
Check(await Database.IsReady(admin,default),"Readiness failed");
await Sql(await File.ReadAllTextAsync("scripts/Grant-Runtime-Access.sql"));
await Sql("""
    INSERT INTO gc.media_spaces(guild_id,role_id,channel_id,alerts_id,after_message) VALUES ('1','22','33','44','1');
    INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,metadata,source_hash,listed)
    VALUES ('11111111-1111-1111-1111-111111111111','local/manual','1111AAAA2222AAAA','2222AAAA1111AAAA','path','Operation Birch','Alpha','', '{}','{"data":{"map":"Everon"}}','a',true),
           ('22222222-2222-2222-2222-222222222222','local/manual','ABCDEF1234567890','2222AAAA1111BBBB','path','Hidden','Alpha','', '{}','{}','b',false),
           ('33333333-3333-3333-3333-333333333333','local/manual','1111AAAA2222BBBB','2222AAAA1111CCCC','path','An older mission','Alpha','', '{}','{}','c',true);
    INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
    VALUES (gen_random_uuid(),gen_random_uuid(),'history',1,'{"connectedPlayers":2,"phases":[{"phase":"GAME"}],"scenarioResource":"{1111AAAA2222AAAA}Missions/Birch.conf","status":"completed"}',
        'world',extract(epoch FROM now())::bigint-10,true,true,0);
    """);
await Sql(ReportedFixtures.Posted());
settings.Username="gc_web";
await using var db=Database.Open(settings.ConnectionString);
var fixture=new ProviderFixture();
var builder=WebApplication.CreateBuilder(new WebApplicationOptions {EnvironmentName="Development",WebRootPath=Path.GetFullPath("dist")});
builder.Configuration.Sources.Clear();
builder.Configuration.AddInMemoryCollection();
var config=builder.Configuration;
config["Discord:GuildId"]="1";
config["MissionLaunch:ServerId"]=Guid.NewGuid().ToString();
config["MissionLaunch:WorkerKey"]=Guid.NewGuid().ToString("N");
config["Discord:AdminRoleId"]="93";
config["Discord:ClientId"]="3";
config["Discord:ClientSecret"]="mock";
config["Discord:BotToken"]="fixture";
config["Media:TwitchClientId"]="fixture";
config["Media:TwitchClientSecret"]="fixture";
config["ConnectionStrings:Gc"]=settings.ConnectionString;
config["Auth:KeysPath"]=Path.GetFullPath(".local/media-test-keys");
config["GameControl:ApiKey"]=Guid.NewGuid().ToString("N");
builder.Services.AddSingleton<CatalogBrowseCache>();
builder.Services.AddSingleton<MissionMods>();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
using var key=RSA.Create(2048);
var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
using var generated=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
// Schannel requires a keyed certificate handle for the loopback HTTPS listener.
using var cert=X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12),null);
builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0,l=>l.UseHttps(cert)));
builder.Services.AddSingleton(db);
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PlayerLeaderboard>();
MediaRoutes.Configure(builder.Services);
Identity.Configure(builder);
builder.Services.RemoveAll<IHostedService>();
builder.Services.AddSingleton<IHttpClientFactory>(fixture);
builder.Services.Configure<OAuthOptions>("discord",o=>o.Backchannel=fixture.CreateClient("oauth"));
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
await using var app=builder.Build();
app.UseAuthentication();
app.UseAuthorization();
MediaRoutes.Map(app);
Identity.Map(app);
CommunityEvents.Map(app);
MissionReviewRoutes.Map(app);
Integrations.Map(app);
var sessionData=app.MapGroup("/api/session-data");
sessionData.AddEndpointFilter(async (context,next)=>{
    context.HttpContext.Response.Headers.CacheControl="private, no-store";
    return await next(context);
});
GameRecordRoutes.Map(app,app.MapGroup("/api/admin").RequireAuthorization(SiteNavigation.AdminPolicy),sessionData);
MissionRoutes.Map(sessionData.MapGroup("/missions/{server:guid}"),ctx=>Guid.Parse((string)ctx.Request.RouteValues["server"]!),publicReport:true);
AdminData.MapRecordings(app,sessionData,publicReport:true);
PlaybackRoutes.Map(app,app.MapGroup("/api/admin").RequireAuthorization(SiteNavigation.AdminPolicy),sessionData);
MissionEditor.Map(app);
WebMissionLaunch.Map(app);
app.MapGet("/fixture/backup",()=>Results.NoContent()).RequireAuthorization(SiteNavigation.AdminPolicy);
AdminWorkspace.Map(app);
DataExplorer.Map(app,app.MapGroup("/api/admin").RequireAuthorization(SiteNavigation.AdminPolicy));
AccountModeration.Map(app.MapGroup("/api/admin").RequireAuthorization(ReportWriteRequirement.Policy));
await app.StartAsync();
HttpClient Client()=>new(new HttpClientHandler{AllowAutoRedirect=false,
    ServerCertificateCustomValidationCallback=(_,current,_,_)=>current?.Equals(cert)==true}){BaseAddress=new Uri(app.Urls.Single())};
var store=app.Services.GetRequiredService<MediaStore>();
var bot=app.Services.GetRequiredService<MediaDiscord>();
var access=app.Services.GetRequiredService<DiscordDeveloperAccess>();
var providers=app.Services.GetRequiredService<MediaProviders>();
var cache=app.Services.GetRequiredService<IMemoryCache>();
var sync=new MediaSync(store,bot,access,providers,new GameChat(),NullLogger<MediaSync>.Instance);
await bot.Load(default);
var space=bot.Current!;
var mission=Guid.Parse("11111111-1111-1111-1111-111111111111");
var hidden=Guid.Parse("22222222-2222-2222-2222-222222222222");
using var visitor=Client();
async Task<MediaPage> Page(string query="")=>(await visitor.GetFromJsonAsync<MediaPage>("/api/media"+query))!;
async Task<JsonElement> Me(HttpClient client,string query="")=>await client.GetFromJsonAsync<JsonElement>("/api/media/me"+query);
async Task Expect(Task<HttpResponseMessage> task,HttpStatusCode expected)
{
    using var response=await task;
    Check(response.StatusCode==expected,$"{response.RequestMessage?.RequestUri?.AbsolutePath}: expected {expected}, got {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
}
async Task<string> Consent(HttpClient client,string subject,HttpResponseMessage start,bool media)
{
    Check(start.StatusCode==HttpStatusCode.Redirect,"Challenge absent "+start.StatusCode);
    var parameters=QueryHelpers.ParseQuery(start.Headers.Location!.Query);
    Check(parameters["scope"].ToString().Split(' ').Contains("connections")==media,"Wrong OAuth scope");
    Check(parameters.ContainsKey("code_challenge"),"No OAuth PKCE");
    fixture.Subject=subject;
    var uri=QueryHelpers.AddQueryString("/auth/discord/callback","state",parameters["state"].ToString())+"&code=fixture";
    using var callback=await client.GetAsync(uri);
    Check(callback.StatusCode==HttpStatusCode.Redirect,"Callback failed "+await callback.Content.ReadAsStringAsync());
    if(!media && subject is "88" or "12")
    {
        var set=callback.Headers.GetValues("Set-Cookie").ToList();
        var menu=set.Single(h=>h.StartsWith("__Host-GC.Menu="));
        var login=set.Single(h=>h.StartsWith("__Host-GC.Session="));
        static string? Expires(string header)=>header.Split(';',StringSplitOptions.TrimEntries)
            .FirstOrDefault(p=>p.StartsWith("expires=",StringComparison.OrdinalIgnoreCase));
        Check(Expires(menu)!=null && Expires(menu)==Expires(login),"Display marker must expire with the login");
        var scope=menu.Split(';')[0].Split('=')[1];
        Check(scope.Length==32 && set.Any(h=>h.StartsWith("__Host-GC.FirstMenu="+scope+";") &&
            h.Contains("max-age=30",StringComparison.OrdinalIgnoreCase))==(subject=="88"),"Sign-in navigation hint scope");
    }
    return callback.Headers.Location!.ToString();
}
async Task<HttpClient> SignIn(string subject)
{
    var client=Client();
    var result=await Consent(client,subject,await client.GetAsync("/auth/discord"),false);
    Check(result.EndsWith("/account.html",StringComparison.Ordinal),"Login did not return to account");
    return client;
}
async Task<string> Csrf(HttpClient client)
{
    var token=(await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf")).GetProperty("token").GetString()!;
    client.DefaultRequestHeaders.Add("X-CSRF-TOKEN",token);
    return token;
}
Check((await Page()).Items.Count==3 && !(await Me(visitor)).GetProperty("publish").GetBoolean(),"Public originals");
var home=await visitor.GetStringAsync("/media");
Check(home.Contains("<title>Media — Global Conflicts</title>") && home.Contains("og:image") &&
    !home.Contains("<!--media-share-->"),"Public preview");
await Expect(visitor.GetAsync("/api/media?kind=sound"),HttpStatusCode.BadRequest);
await Expect(visitor.GetAsync("/api/media?limit=1000"),HttpStatusCode.BadRequest);
await Expect(visitor.GetAsync("/api/media/missions"),HttpStatusCode.Unauthorized);
var listed=await store.Choices("",default);
Check(listed.Length==2 && listed[0].Id==mission && listed[0].LastPlayed.HasValue,"Mission ordering");
Check((await store.Choices("everon",default)).Single().Id==mission &&
    (await store.Choices("hidden",default)).Length==0,"Map search and listed filter");
Check(await store.ResolveMission(" operation BIRCH ",default)==mission &&
    await store.ResolveMission("Birch",default)==null && await store.ResolveMission("hidden",default)==null,
    "Only a full and unambiguous mission name can skip the list");
Check(MediaCommands.Label(listed[0],DateTime.UtcNow).StartsWith("Today") &&
    MediaCommands.Commands().Length==2,"Command choices");
Check(MediaCommands.MessageId("https://discord.com/channels/1/33/101",space)=="101" &&
    MediaCommands.MessageId("https://discord.com/channels/1/44/101",space)==null,"Cross-channel link");
Check(MediaSetup.Available("Media",["Media","GC Media"]) is null,"Existing roles must not be repurposed");
var prior=(Allow:123UL,Deny:1UL<<17);
var granted=MediaRooms.Grant(prior,MediaRooms.Moderate);
Check(granted.Allow==(prior.Allow|MediaRooms.Moderate) && granted.Deny==prior.Deny &&
    MediaRooms.Grant(granted,MediaRooms.Moderate)==granted && (MediaRooms.Moderate & (1UL<<15))==0,
    "Unrelated channel permissions changed");
Check(MediaRooms.Topic(MediaRooms.Topic("Existing topic"))=="Existing topic\n"+MediaRooms.Notice,
    "Existing topic lost or repeated");
Console.WriteLine("PASS migrations, runtime grants, gallery, recent/listed missions, commands and channel scoping");

var parsed=MediaDiscord.Parse(fixture.Upload(),"33")!;
Check(parsed.Files.Length==2 && MediaDiscord.Parse(fixture.Upload(),"44")==null,"Unsafe attachment accepted");
await bot.Receive(parsed with {Author="12"},space,default);
Check((await Page()).Items.Count==3,"Non-creator published");
await bot.CatchPost(space,fixture.Message,default);
Check((await Page()).Items.Count==5,"Tag command arrived before upload event");
await bot.CatchUp(space,default);
await bot.Receive(parsed,space,default);
var first=await Page("?limit=2");
var photo=first.Items.Single(i=>i.Kind=="photo");
var video=first.Items.Single(i=>i.Kind=="video");
var creator=photo.CreatorId!.Value;
var file=$"/api/media/{photo.Id}/file";
Check(first.Next==2 && video.GroupId==photo.GroupId && photo.Files==2 && photo.Creator=="Field reporter" &&
    (await Page("?offset=2")).Items.Count==3,"Discord attribution, paging or idempotency");
Check(!(await visitor.GetStringAsync("/api/media")).Contains("test-one") && photo.Key is null,"Leaked attachment URL");
cache.Remove("media:"+fixture.Message);
fixture.Signature="test-two";
fixture.Throttle=true;
var lookups=fixture.Lookups;
var redirects=await Task.WhenAll(Enumerable.Range(0,6).Select(_=>visitor.GetAsync(file)));
Check(redirects.All(r=>r.StatusCode==HttpStatusCode.Redirect && r.Headers.Location!.Host=="cdn.discordapp.com" &&
    r.Headers.Location.Query.Contains("test-two") && r.Headers.CacheControl!.NoStore) && fixture.Lookups==lookups+2,"CDN refresh or rate limit retry not shared");
Check(await store.Tag(null,fixture.Message,mission,"12",false,default)==0 &&
    await store.Tag(null,fixture.Message,hidden,"11",false,default)==0,"Unauthorized or hidden mission");
Check(await store.Tag(null,fixture.Message,mission,"11",false,default)==2 &&
    (await Page("?mission="+mission)).Items.Count==2 && (await Page("?search=birch")).Items.Count==2,"Discord group tag");
var photoPreview=await visitor.GetStringAsync("/media?post="+photo.Id);
Check(photoPreview.Contains("A &amp; B &lt;b&gt;photo&lt;/b&gt;") && !photoPreview.Contains("<b>photo") &&
    photoPreview.Contains("Operation Birch") && photoPreview.Contains("Field reporter") &&
    photoPreview.Contains("https://new.globalconflicts.net"+file) && !photoPreview.Contains("cdn.discordapp.com"),
    "Unsafe or incomplete photo share preview");
var videoPreview=await visitor.GetStringAsync("/media?post="+video.Id);
Check(videoPreview.Contains("og:video") && videoPreview.Contains("/api/media/"+video.Id+"/file"),
    "Clip share preview");
Console.WriteLine("PASS Discord intake, unsafe-file rejection, URL renewal, attribution, deduplication and group tagging");

using var owner=await SignIn("11");
using var member=await SignIn("12");
using var moderator=await SignIn("99");
using var staff=await SignIn("77");
using var gm=await SignIn("78");
using var developer=await SignIn("79");
using var other=await SignIn("14");
await DonationChecks.Run(visitor,config,db,Sql);
await Expect(owner.PutAsJsonAsync("/api/account/donations/paypal-reminder",new { enabled=true,days=30 }),HttpStatusCode.BadRequest);
var me=await Me(owner);
Check(me.GetProperty("creatorId").GetGuid()==creator && me.GetProperty("publish").GetBoolean() &&
    !(await Me(member)).GetProperty("publish").GetBoolean() && (await Me(gm)).GetProperty("moderate").GetBoolean(),"Role separation");
Check((await Page("?creator="+creator)).Items.All(i=>i.Creator=="Test11"),"Discord first-login attribution");
var staffMe=await Me(staff);
Check(!staffMe.GetProperty("moderate").GetBoolean() && !staffMe.GetProperty("publish").GetBoolean(),
    "Staff role alone must be read-only");
await Sql("""
    INSERT INTO gc.external_identities(provider,subject,user_id,display_name)
        SELECT 'steam','76561198000000011',user_id,'Test11' FROM gc.external_identities
        WHERE provider='discord' AND subject='11';
    INSERT INTO gc.game_identity_observations(identity,steam_id,server_id,mission_id)
        VALUES ('66666666-6666-6666-6666-666666666666','76561198000000011',gen_random_uuid(),gen_random_uuid());
    """);
const string profilePath="/api/account/game/player/media?identity=66666666-6666-6666-6666-666666666666";
Check((await owner.GetFromJsonAsync<JsonElement>(profilePath)).GetProperty("creatorId").GetGuid()==creator,
    "Game profile is missing the creator");
await Expect(member.GetAsync(profilePath),HttpStatusCode.Forbidden);
await Expect(visitor.GetAsync(profilePath),HttpStatusCode.Unauthorized);
await PlayerStatisticsChecks.Run(visitor,owner,member,staff,db,Sql);
await using(var combatWorker=Database.Open(new NpgsqlConnectionStringBuilder(settings.ConnectionString){Username="gc_worker"}.ConnectionString))
    await RecordedCombatChecks.Run(owner,staff,db,combatWorker,Sql,()=>AdministrationDiagnostics.Check(db,config,default));
await Expect(staff.GetAsync(profilePath),HttpStatusCode.Forbidden);
await Expect(staff.GetAsync("/api/media/missions?search=Birch"),HttpStatusCode.OK);
await Expect(member.GetAsync("/api/media/missions"),HttpStatusCode.Forbidden);
var path="/api/media/"+photo.Id;
await Expect(visitor.DeleteAsync(path),HttpStatusCode.Unauthorized);
await Expect(owner.DeleteAsync(path),HttpStatusCode.BadRequest);
await Expect(owner.PostAsJsonAsync($"/api/catalog/{mission}/reviews",new { vote="up" }),HttpStatusCode.BadRequest);
var token=await Csrf(owner);
await Csrf(member);await Csrf(moderator);await Csrf(staff);await Csrf(gm);await Csrf(developer);await Csrf(other);
await DonationChecks.Reminders(visitor,owner,member,app.Services,db,fixture,Sql);
config["Discord:MemberRoleId"]="22";
await EventChecks.Run(visitor,owner,other,moderator,db,Sql,config);
config["Discord:MemberRoleId"]=null;
await ReviewChecks.Run(visitor,owner,member,developer,mission,hidden,db,Sql,config["GameControl:ApiKey"]!);
await Expect(other.PutAsJsonAsync(path+"/caption",new {caption="No"}),HttpStatusCode.NotFound);
await Expect(gm.PutAsJsonAsync(path+"/caption",new {caption=new string('x',241)}),HttpStatusCode.BadRequest);
await Expect(gm.PutAsJsonAsync(path+"/caption",new {caption="Field report"}),HttpStatusCode.NoContent);
await bot.Reconcile(fixture.Message,parsed,default);
Check((await Page("?search=Field%20report")).Items is [{Title:"Field report"}],"GM caption lost to a refresh");
await Expect(member.PostAsync("/api/media/connect/youtube",null),HttpStatusCode.Forbidden);
await Expect(member.DeleteAsync(path),HttpStatusCode.NotFound);
await Expect(other.PutAsync(path+"/mission/"+mission,null),HttpStatusCode.NotFound);
await Expect(owner.DeleteAsync(path+"/mission"),HttpStatusCode.NoContent);
Check((await Page("?mission="+mission)).Items.Count==0,"Tag not cleared");
await Expect(gm.PutAsync(path+"/mission/"+mission,null),HttpStatusCode.NoContent);
Check((await Page("?mission="+mission)).Items.Count==2,"Moderator tag failed");
fixture.Failed=true;
await Expect(owner.PutAsync(path+"/mission/"+mission,null),HttpStatusCode.Forbidden);
fixture.Failed=false;
Console.WriteLine("PASS real OAuth, session cookies, CSRF, ownership, PR access and fail-closed role checks");
async Task<string> Connect(string provider,string subject="11")
{
    var route="/api/media/connect/"+provider;
    owner.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
    var result=await Consent(owner,subject,await owner.PostAsync(route,
        new FormUrlEncodedContent(new Dictionary<string,string>{{"__RequestVerificationToken",token}})),true);
    owner.DefaultRequestHeaders.Add("X-CSRF-TOKEN",token);
    return result;
}
Check((await Connect("youtube","12")).Contains("mediaError=access") &&
    (await Me(owner)).GetProperty("publish").GetBoolean(),"Cross-account consent");
fixture.Unverified=true;
Check((await Connect("youtube")).Contains("mediaError=youtube"),"Accepted unverified channel");
fixture.Unverified=false;
foreach(var provider in new[]{"youtube","twitch"})
{
    var url=await Connect(provider);
    var choice=QueryHelpers.ParseQuery(new Uri(owner.BaseAddress!,url).Query)["mediaChoice"].ToString();
    Check(Guid.TryParse(choice,out _),"Missing verified choice "+url);
    var pick=await Me(owner,"?choice="+choice);
    Check(pick.GetProperty("selection").GetProperty("channels").GetArrayLength()==1,"Incorrect channel selection");
    var activation="/api/media/activate/"+choice+"/0";
    await Expect(other.PostAsync(activation,null),HttpStatusCode.NotFound);
    await Expect(owner.PostAsync(activation,null),HttpStatusCode.NoContent);
    await Expect(owner.PostAsync(activation,null),HttpStatusCode.NotFound);
}
var channels=await store.Channels(creator,default);
var youtube=channels.Single(c=>c.Provider=="youtube");
var twitch=channels.Single(c=>c.Provider=="twitch");
Check(channels.Count==2 && !await store.Link(creator,"youtube","taken","Other",default),"Provider duplication");
var profiles=await visitor.GetFromJsonAsync<MediaCreator[]>("/api/media/creators?search=Test11");
Check(profiles is [{Posts:2,YouTube:ProviderFixture.YouTube,Twitch:"Player11"}],"Creator credits and channel links");
await Expect(visitor.GetAsync("/api/media/creators?manage=true"),HttpStatusCode.Forbidden);
Check(await store.Claim(default) is not null,"Source claim");
Check(MediaProviders.Matches("#ArmaReforger night")&&!MediaProviders.Matches("ReforgerXYZ"),"Game match");
Check((await providers.Read(youtube,default)).Videos is [{Live:false}],"Keyless YouTube feed");
MediaVideo[] archive=[new("z1234567890","",DateTime.UtcNow.AddMonths(-1),false)];
Check((await providers.Read(youtube,default,archive)).Videos.Any(v=>v.Title.Contains("Updated title")),"Older video not updated");
fixture.Private=true;
Check((await providers.Read(youtube,default,archive)).Unavailable?.Contains("z1234567890")==true,"Removed video stayed public");
config["Media:YouTubeApiKey"]="fixture";
Check((await providers.Read(youtube,default)).Videos.Length==0,"Private video found");
fixture.Private=false;
Check((await providers.Read(youtube,default)).Videos is [{Live:true}],"YouTube live state");
fixture.Live=false;
await sync.Poll(space,youtube,default);
fixture.Live=true;
await sync.Poll(space,twitch,default);
await sync.Poll(space,twitch,default);
await sync.Alerts(space,default);await sync.Alerts(space,default);
Check(fixture.Posts==3 && (await Page("?kind=live")).Items.Count==1 &&
    (await Page("?creator="+creator)).Items.Count==5,"Relevant new uploads and live alerts exactly once");
fixture.Live=false;
await sync.Poll(space,twitch,default);
await bot.Clean(space,default);
Check((await Page("?kind=live")).Items.Count==0 && fixture.Deletes.Count==1,"Offline stream remains");
await store.Save(twitch,new([new("live-321","Test outage",DateTime.UtcNow,true)],true),default);
await sync.Alerts(space,default);
await Sql("UPDATE gc.media_posts SET verified_at=now()-interval '11 minutes' WHERE remote_id='live-321'");
await store.Expire(default);
await bot.Clean(space,default);
Check((await Page("?kind=live")).Items.Count==0 && fixture.Deletes.Count==2,"Stale live alert left in Discord");
await store.Save(youtube,new([new("z1234567890","Reforger | Old link",DateTime.UtcNow.AddMinutes(1),false)],false),default);
await sync.Alerts(space,default);
await Sql("UPDATE gc.media_posts SET verified_at=now()-interval '2 days' WHERE remote_id='z1234567890'");
Check(await store.Older(youtube.Id,default) is [{Id:"z1234567890"}],"Review queue");
await sync.Poll(space,youtube,default);
await bot.Clean(space,default);
Check(fixture.Deletes.Count==3 && (await Page("?search=Old%20link")).Items.Count==0,"Deleted provider video or alert remains");
var yt=(await Page("?creator="+creator)).Items.Single(p=>p.Provider=="youtube");
await Expect(gm.DeleteAsync("/api/media/"+yt.Id),HttpStatusCode.NoContent);
await sync.Poll(space,youtube,default);
await sync.Alerts(space,default);
Check((await Page("?post="+yt.Id)).Items.Count==0 && fixture.Posts==5,"Moderated video resurrected");
await Expect(owner.DeleteAsync("/api/media/channels/"+twitch.Id),HttpStatusCode.NoContent);
Check(await store.Link(creator,"twitch","521","Player11",default,false),"Profile-only channel");
var profileOnly=(await store.Channels(creator,default)).Single(c=>c.Provider=="twitch");
Check(!profileOnly.AlertsEnabled,"Profile-only channel silently enabled alerts");
await sync.Poll(space,profileOnly,default);
Check(await store.Link(creator,"twitch","521","Player11",default),"Upgrade after explicit opt-in");
await Expect(owner.DeleteAsync("/api/media/channels/"+profileOnly.Id),HttpStatusCode.NoContent);
Check((await store.Channels(creator,default)).Count==1 && (await Page("?creator="+creator)).Items.Count==2,"Disconnect cleanup");
Console.WriteLine("PASS channel consent and selection, provider filters, live-to-offline, notifications, disconnect and tombstones");

var role="/api/media/creators/"+creator+"/role";
await Expect(other.DeleteAsync(role),HttpStatusCode.Forbidden);
await Expect(staff.DeleteAsync(role),HttpStatusCode.Forbidden);
await Expect(gm.DeleteAsync(role),HttpStatusCode.NoContent);
Check(!(await Me(owner)).GetProperty("publish").GetBoolean(),"Revoke did not take effect");
await Expect(owner.PutAsync(path+"/mission/"+mission,null),HttpStatusCode.Forbidden);
await Expect(gm.DeleteAsync(path),HttpStatusCode.NoContent);
Check((await Page("?creator="+creator)).Items.Count==0,"Message not hidden");
await Expect(visitor.GetAsync(file),HttpStatusCode.NotFound);
Check(await visitor.GetStringAsync("/media?post="+photo.Id)==home,"Removed photo preview leaked");
fixture.CanPublish=true;
await bot.Receive(parsed,space,default);
Check((await Page("?creator="+creator)).Items.Count==0,"Moderated Discord post resurrected");
fixture.FailDelete=true;
try { await bot.Clean(space,default);throw new Exception("Delete outage not detected"); }
catch(HttpRequestException) { }
fixture.FailDelete=false;
await Sql("UPDATE gc.media_deletions SET retry_at=now()");
await bot.Clean(space,default);
Check(fixture.Deletes.Contains("/api/v10/channels/33/messages/"+fixture.Message),"Lost remote delete during outage");
fixture.Message=(ulong.Parse(fixture.Message)+100).ToString();
fixture.Member="14";
var fresh=MediaDiscord.Parse(fixture.Upload(),"33")!;
await bot.Receive(fresh,space,default);
var removed=(await Page("?kind=photo")).Items.First();
fixture.Deleted=true;
cache.Remove("media:"+fixture.Message);
await Expect(visitor.GetAsync("/api/media/"+removed.Id+"/file"),HttpStatusCode.NotFound);
Check((await Page()).Items.Count==3,"Missed Discord delete not recovered");
Console.WriteLine("PASS revoke, moderated message removal, deletion retries, missed Discord deletion and cached-file denial");
Check(await MediaRooms.Switch(db,space,"88",DateTimeOffset.UtcNow,default),"Switch to original #media");
var active=(await store.Space(default))!;
Check(active.Uploads=="88" && active.Role==space.Role && active.Alerts==space.Alerts &&
    ulong.Parse(active.After)>ulong.Parse(fixture.Message),"Pinned IDs or cutoff changed");
fixture.Deleted=false;
using var rest=bot.Bot();
Check(!await MediaRooms.Retire(rest,db,active,default) && !fixture.Retired,"Deleted a channel with messages");
fixture.Deleted=true;
fixture.OriginalName="unrelated";
Check(!await MediaRooms.Retire(rest,db,active,default) && !fixture.Retired,"Deleted a repurposed channel");
fixture.OriginalName="gc-media";
Check(await MediaRooms.Retire(rest,db,active,default) && await MediaRooms.Retire(rest,db,active,default)
    && fixture.Retired && fixture.Deletes.Count(p=>p=="/api/v10/channels/33")==1,"Retire only the empty setup channel once");
var historic=fresh with {Files=[fresh.Files[0] with {Id="981"}],Message="810"};
await bot.Receive(historic,active,default);
await bot.Receive(historic with {Message="812"},space,default);
Check((await Page()).Items.Count==3,"An old or unpinned upload was imported");
Console.WriteLine("PASS GM editing, game-profile permissions, preserved Discord access, channel handover, no backfill");
// Simulate a rolling restart. The previous process saved Discord events, but
// neither the new socket nor Discord's membership REST endpoint is available.
await Accounts.SignInDiscord(db,"88","Test88",default);
var at=DateTime.UtcNow;
await RoleReconciliation.StoreCatalog(db,"1",[new("93","Admin",0xabcdef,[]),new("22","Media",0,[]),
    new("81","Member",0x3498db,[]),new("82","Voter",0x9b59b6,[])],at,default);
await DiscordMemberRoles.SaveMany(db,"1",[new("88",true,["93"],"Leader","Test88"),
    new("12",true,["22"],null,"Test12"),new("500",true,["93"],null,"Unlinked")],at,default);
await DiscordMemberRoles.Save(db,"1","88",false,[],at.AddMinutes(-1),default,null,null);
Check(await DiscordMemberRoles.Read(db,"1","500",DateTime.UnixEpoch,default)==null,"Synced unlinked user");
var priorReads=fixture.RoleReads;
fixture.RolesOffline=true;
using var coldLogin=await SignIn("15");
using var siteAdmin=await SignIn("88");
const string profile="/api/account/settings/profile";
var warm=(await siteAdmin.GetFromJsonAsync<JsonElement>(profile)).GetProperty("membership");
Check(warm.GetProperty("cached").GetBoolean() && warm.GetProperty("roles")[0].GetProperty("name").GetString()=="Admin" &&
    (await member.GetFromJsonAsync<JsonElement>("/api/account/roles")).GetProperty("roles")[0].GetProperty("name").GetString()=="Media"
    && priorReads==fixture.RoleReads,"Sign-in and restored display needed outbound role requests");
await Expect(siteAdmin.GetAsync("/api/admin/workspace/overview?days=7"),HttpStatusCode.Forbidden);
fixture.RolesOffline=false;
access.Invalidate("88");
try
{
    await Sql("REVOKE SELECT ON gc.users FROM gc_web");
    await Expect(siteAdmin.GetAsync("/account.html"),HttpStatusCode.OK);
    await Expect(visitor.GetAsync("/account.html"),HttpStatusCode.Redirect);
    foreach(var route in new[]{profile,"/api/navigation","/admin"})
    {
        using var unavailable=await siteAdmin.GetAsync(route);
        Check(unavailable.StatusCode==HttpStatusCode.ServiceUnavailable &&
            !unavailable.Headers.TryGetValues("Set-Cookie",out _),"Session failure must not clear a valid login at "+route);
    }
}
finally { await Sql("GRANT SELECT ON gc.users TO gc_web"); }
await Expect(siteAdmin.GetAsync(profile),HttpStatusCode.OK);
Console.WriteLine("PASS cold OAuth, persisted role labels without REST, database recovery, stale role denial");
foreach(var (client,mode) in new[]{(staff,"read"),(gm,"write"),(developer,"admin"),(siteAdmin,"admin")})
{
    Check((await client.GetStringAsync("/admin")).Contains($"data-access=\"{mode}\""),"Workspace mode "+mode);
    Check((await client.GetStringAsync("/players")).Contains("data-write=\"true\"")==(mode!="read"),"Player directory mode");
    await Expect(client.GetAsync("/fixture/backup"),mode=="admin"?HttpStatusCode.NoContent:HttpStatusCode.Forbidden);
    Check((await client.GetFromJsonAsync<JsonElement>("/api/mission-launch/access")).GetProperty("allowed").GetBoolean(),
        "Mission launch access "+mode);
    await Expect(client.GetAsync("/api/mission-launch/manual"),mode=="read"?HttpStatusCode.Forbidden:HttpStatusCode.NoContent);
    Check((await client.GetStringAsync("/api/navigation")).Contains("/admin")!=(client==developer),"Explore role boundary");
    await Expect(client.GetAsync("/api/admin/workspace/issues?days=7"),mode=="read"?HttpStatusCode.Forbidden:HttpStatusCode.OK);
    var day=DateTimeOffset.UtcNow.ToUnixTimeSeconds()-86400;
    foreach(var route in new[]{"players?days=7",$"players/timeline?from={day}&until={day+3600}",
        "review/accounts","review/media","review/activity"})
        await Expect(client.GetAsync("/api/admin/workspace/"+route),HttpStatusCode.OK);
    await Expect(client.GetAsync("/api/admin/game/player/records?identity=test"),HttpStatusCode.OK);
    await Expect(client.GetAsync("/api/mission-editor/access"),mode=="read"?HttpStatusCode.Forbidden:HttpStatusCode.NoContent);
    await Expect(client.GetAsync("/api/admin/explorer?stream=session"),mode=="admin"?HttpStatusCode.OK:HttpStatusCode.Forbidden);
    await Expect(client.PostAsJsonAsync("/api/admin/game/player/records?identity=test",new {kind="invalid",message="test"}),
        mode=="read"?HttpStatusCode.Forbidden:HttpStatusCode.BadRequest);
}
await Expect(staff.PostAsJsonAsync("/api/admin/accounts/"+Guid.NewGuid()+"/moderation",new {action="remove",expectedStatus="active"}),HttpStatusCode.Forbidden);
await Expect(staff.PostAsJsonAsync("/api/admin/workspace/media/"+Guid.NewGuid(),new {action="restore",revision="1",files=1}),HttpStatusCode.Forbidden);
await Expect(moderator.GetAsync("/api/admin/workspace/players?days=7"),HttpStatusCode.Forbidden);
Console.WriteLine("PASS staff reads, GM writes, role-specific navigation and protected moderation");
// Exercise the real launch queue with a disposable server ID and no hosted worker.
var launchPath="/api/mission-launch/"+mission;
var launchRequest=new { requestId=Guid.NewGuid() };
await Sql($"UPDATE gc.catalog_missions SET scenario_path='Missions/Birch.conf',available=true WHERE id='{mission}'");
await Expect(staff.GetAsync(launchPath+"/mods"),HttpStatusCode.OK);
await Expect(staff.PostAsJsonAsync(launchPath,launchRequest),HttpStatusCode.OK);
var queued=await staff.GetFromJsonAsync<JsonElement>(launchPath+"/"+launchRequest.requestId);
Check(queued.GetProperty("status").GetString()=="queued","Staff mission request was not queued");
await Expect(gm.GetAsync(launchPath+"/"+launchRequest.requestId),HttpStatusCode.NotFound);
config["Discord:MemberRoleId"]="22";
foreach(var restricted in new[]{other,moderator})
{
    Check(!(await restricted.GetFromJsonAsync<JsonElement>("/api/mission-launch/access")).GetProperty("allowed").GetBoolean(),
        "Launch allowed without a Staff, GM, Developer or Admin role");
    await Expect(restricted.GetAsync(launchPath+"/mods"),HttpStatusCode.Forbidden);
    await Expect(restricted.PostAsJsonAsync(launchPath,new { requestId=Guid.NewGuid() }),HttpStatusCode.Forbidden);
}
Check((await other.GetStringAsync("/admin?view=tools")).Contains("data-access=\"member\"") &&
    !(await other.GetStringAsync("/admin")).Contains("systemTools") &&
    !(await other.GetStringAsync("/api/navigation")).Contains("/admin"),"Member workspace access");
foreach(var route in new[]{"overview?days=90","sessions","players?days=7","review/accounts","review/media","review/activity"})
    await Expect(other.GetAsync("/api/admin/workspace/"+route),HttpStatusCode.OK);
Check(!(await other.GetStringAsync("/api/admin/workspace/review/accounts")).Contains("\"discord\""),"Member identity disclosure");
await Expect(other.GetAsync("/api/admin/workspace/issues?days=7"),HttpStatusCode.Forbidden);
await Expect(other.GetAsync("/api/admin/game/player/records?identity=test"),HttpStatusCode.Forbidden);
var exportPath=$"/api/admin/workspace/sessions/{Guid.NewGuid()}/{Guid.NewGuid()}/log?from=0&until=30&download=true";
foreach(var reader in new[]{other,staff})await Expect(reader.GetAsync(exportPath),HttpStatusCode.Forbidden);
foreach(var op in new[]{"hide","remove","restore"})
    await Expect(other.PostAsJsonAsync("/api/admin/workspace/media/"+Guid.NewGuid(),new {action=op,revision="1",files=1}),HttpStatusCode.Forbidden);
foreach(var reader in new[]{staff,other})
    foreach(var op in new[]{"hide","ban","remove","sign-out","restore","reset-name"})
        await Expect(reader.PostAsJsonAsync("/api/admin/accounts/"+Guid.NewGuid()+"/moderation",new {action=op,expectedStatus="active"}),HttpStatusCode.Forbidden);
config["Discord:MemberRoleId"]=null;
await AdministrationChecks.Run(visitor,member,siteAdmin,staff,admin,db,fixture,access);
const string notePath="/api/admin/game/player/records?identity=midnight-one";
var privateEntry=new {kind="note",message="Staff review fixture",adminOnly=true};
await Expect(staff.PostAsJsonAsync(notePath,privateEntry),HttpStatusCode.Forbidden);
await Expect(gm.PostAsJsonAsync(notePath,privateEntry),HttpStatusCode.NoContent);
Check((await staff.GetStringAsync(notePath)).Contains("Staff review fixture"),"Staff cannot view a GM note");
await Expect(other.GetAsync(notePath),HttpStatusCode.Forbidden);
var smoke=await AdministrationDiagnostics.Check(db,config,default,roles:app.Services.GetRequiredService<AccountRoles>());
Check(smoke.GetProperty("verified").GetBoolean() && smoke.GetProperty("inspected").GetBoolean() &&
    smoke.GetProperty("publicDirectory").GetBoolean() &&
    smoke.GetProperty("personalRank").ValueKind!=JsonValueKind.False &&
    smoke.GetProperty("playerStats").EnumerateObject().All(x=>x.Value.GetBoolean()) &&
    !smoke.ToString().Contains("Operation Aspen"),"Aggregate administration diagnostic "+smoke.GetProperty("playerStats"));
Console.WriteLine("PASS packaged admin and creation templates, same read models, private rows excluded");
settings.Username="gc_worker";
await using(var worker=Database.Open(settings.ConnectionString))
{
    await PlatformChecks.Run(db,worker,admin);
    await MissionReportingChecks.Run(db,admin,worker);
    await ServerLogChecks.Run(admin,db,worker,visitor,staff,gm,developer,config);
    await ReportingAccessChecks.Run(admin,visitor,member,staff);
}
await app.StopAsync();
