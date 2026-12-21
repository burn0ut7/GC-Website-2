using GC.Web;
using System.Text.Json;
using static GC.Web.GameChat;

if (args is ["--warnings",var port,var archive])
{
    await WarningTests.Run(int.Parse(port),archive);
    return;
}

WarningTests.CheckMentions();
foreach (var permission in new[]{Discord.ChannelPermission.SendPolls, Discord.ChannelPermission.AttachFiles,
    Discord.ChannelPermission.EmbedLinks, Discord.ChannelPermission.MentionEveryone})
{
    var channel=JsonSerializer.SerializeToElement(new {permission_overwrites=new[] {
        new {type=0,id=Guild.ToString(),deny=((ulong)permission).ToString(),allow="0"}
    }});
    var effective=DeveloperPermissions.ChannelPermissions(DeveloperPermissions.PollAccess,channel,"123");
    if ((DeveloperPermissions.PollAccess & ~effective)!=(ulong)permission)
        throw new Exception($"Developer poll setup must detect missing {permission} access");
}
var useCommands=(ulong)Discord.ChannelPermission.UseApplicationCommands;
foreach (var grant in new[]{false,true})
{
    var channel=JsonSerializer.SerializeToElement(new {permission_overwrites=new[] {
        new {type=0,id=Guild.ToString(),deny=useCommands.ToString(),allow="0"},
        new {type=0,id=Member.ToString(),deny="0",allow=grant ? useCommands.ToString() : "0"}
    }});
    var effective=DeveloperPermissions.ChannelPermissions(useCommands,channel,Member.ToString());
    if ((effective & useCommands)!= (grant ? useCommands : 0))
        throw new Exception("Incorrect Member slash command access");
}
{
    using var host=WebApplication.CreateBuilder().Build();
    using var gateway=new DiscordRoleGateway(host.Configuration,host.Services,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscordRoleGateway>.Instance);
    var outageChat=new GameChat();
    var poll=new Request(Guid.NewGuid(),Guid.NewGuid(),[],[]);
    async Task<IResult> Offline(Request request,int expected)
    {
        var http=new DefaultHttpContext();
        http.Request.Body=new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(request,JsonSerializerOptions.Web));
        var result=await outageChat.Handle(http,gateway);
        Check(((IStatusCodeHttpResult)result).StatusCode==expected);
        if(expected==503) Check(http.Response.Headers.RetryAfter=="5");
        return result;
    }
    var reply=JsonSerializer.SerializeToElement(((IValueHttpResult)await Offline(poll,200)).Value,JsonSerializerOptions.Web);
    Check(reply.GetProperty("batch").GetGuid()==poll.Batch && !reply.GetProperty("relayAvailable").GetBoolean()
        && reply.GetProperty("messages").GetArrayLength()==0 && reply.GetProperty("adminMessages").GetArrayLength()==0);
    await Offline(poll with {Batch=Guid.Empty},400);
    await Offline(poll with {AdminMessages=[new("a","test",Guid.NewGuid())]},503);
    await Offline(poll with {AdminReceipts=[new("1","ok")]},503);
    var pending=poll with {Messages=[new("a","test")]};
    await Offline(pending,503);
    var retryDeliveries=0;
    Task Deliver(Line line) { retryDeliveries++; return Task.CompletedTask; }
    await outageChat.Exchange(pending,Deliver,DateTime.UtcNow,default);
    await outageChat.Exchange(pending,Deliver,DateTime.UtcNow,default);
    Check(retryDeliveries==1);
    var lostReply=poll with {Batch=Guid.NewGuid()};
    await outageChat.Exchange(lostReply,Deliver,DateTime.UtcNow,default);
    await Offline(lostReply,503);
}
var chat=new GameChat();
var now=DateTime.UtcNow;
var session=Guid.NewGuid();
var sent=new List<Line>();
Task Send(Line text) { sent.Add(text); return Task.CompletedTask; }
void Check(bool result) { if(!result) throw new Exception("Chat invariant failed"); }
const string statusLine="**Global chat · Debrief** — No players are connected.";
Check(OldStatus(1,1,Discord.MessageSource.Bot,statusLine));
Check(!OldStatus(1,2,Discord.MessageSource.Bot,statusLine));
Check(!OldStatus(1,1,Discord.MessageSource.Webhook,statusLine));
Check(!OldStatus(1,1,Discord.MessageSource.User,statusLine));
Check(!OldStatus(1,1,Discord.MessageSource.Bot,"Normal bot message"));
Check(chat.ActiveSession(now)==null);
Task<Reply> Poll() => chat.Exchange(new(session,Guid.NewGuid(),[]),Send,now,default);
void Receive(ulong id) => chat.Enqueue(id,now,new("Alice","Hello\n<test>"),now);
Receive(1);
Check((await Poll()).Messages.Length==0);
Check(chat.ActiveSession(now)==session && chat.ActiveSession(now.AddSeconds(11))==null);
Receive(2);
Receive(2);
var batch=new Request(session,Guid.NewGuid(),[new("Bob","@everyone <@123>")]);
var response=await chat.Exchange(batch,Send,now,default);
Check(response.Messages is [{Name:"Alice",Text:"Hello ‹test›"}]);
Check(sent.Count==1 && sent[0].Name=="Bob" && !sent[0].Text.Contains("@everyone") && !sent[0].Text.Contains("<@"));
Check(await chat.Exchange(batch,Send,now,default)==response && sent.Count==1);
Check((await Poll()).Messages.Length==0);
Receive(3);
session=Guid.NewGuid();
Check((await Poll()).Messages.Length==0);
Receive(4);
now=now.AddSeconds(12);
Check((await Poll()).Messages.Length==0);
for(ulong i=5;i<45;i++) Receive(i);
Check((await Poll()).Messages.Length==4);
Check(Format(new(new string('*',48),new string('*',300))).Text.Length<=2000);
var pair=new Request(session,Guid.NewGuid(),[new("Gray","hello"),new("Jane","hi")]);
try
{
    await chat.Exchange(pair,x=>x.Name=="Jane" ? throw new HttpRequestException() : Send(x),now,default);
    throw new Exception("Expected second post to fail");
}
catch(HttpRequestException) {}
await chat.Exchange(pair,Send,now,default);
await chat.Exchange(pair,Send,now,default);
Check(sent.Skip(1).SequenceEqual(pair.Messages));
var post=System.Text.Json.JsonSerializer.SerializeToElement(Payload(sent[1]));
Check(post.GetProperty("username").GetString()=="Gray" && post.GetProperty("content").GetString()=="hello");
Check(post.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength()==0);
Console.WriteLine("Separate webhook authors, plain message body and partial batch retry passed.");
var names=new GameChatMentions();
names.Add(101,"Wade");
names.Add(101,"wadep1999");
names.Add(101,"WADE");
names.Add(102,"Jane Doe");
names.Add(102,"jane.doe_2");
names.Add(103,"here");
names.Add(103,"everyone");
names.Add(103,"123");
Line Mention(string text)=>Format(new("Player",text),names);
Check(Mention("@ Wade, hi!") is {Text:"<@101>, hi!",MentionIds:["101"]});
Check(Mention("hi @wAdE") is {Text:"hi <@101>",MentionIds:["101"]});
names.Add(202,"wade");
string HashName(string name)=>Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)));
Check(names.Check(HashName("wade"))=="ambiguous" && names.Check(HashName("wadep1999"))=="unique");
Check(names.Check(HashName("everyone"))=="blocked" && names.Check(HashName("absent"))=="unknown");
Check(Mention("@Wade help").MentionIds==null);
Check(Mention("@WadeP1999! @ WadeP1999") is {Text:"<@101>! <@101>",MentionIds:["101"]});
Check(Mention("@jane.doe_2. @Jane Doe") is {Text:@"<@102>\. <@102>",MentionIds:["102"]});
names.Add(203,"Jane");
names.Add(204,"Jane Doe");
Check(Mention("@Jane Doe, hello").MentionIds==null);
foreach (var text in new[]{"@everyone @here","<@&123> <@123> <@!123>","@123","test@wadep1999.com",
    "@WadeP1999more","@@WadeP1999","@wadep1999.tag","@UNKNOWN","@ Jane Doe"})
    Check(Mention(text).MentionIds==null);
var allowed=JsonSerializer.SerializeToElement(Payload(Mention("@wadep1999 @Jane @everyone @here <@&123> <@123>")));
var policy=allowed.GetProperty("allowed_mentions");
Check(policy.GetProperty("parse").GetArrayLength()==0 && policy.GetProperty("roles").GetArrayLength()==0);
Check(policy.GetProperty("users").EnumerateArray().Select(x=>x.GetString()).Order().SequenceEqual(["101","203"]));
Check(!allowed.GetProperty("content").GetString()!.Contains("<@&"));
var forged=JsonSerializer.Deserialize<Line>("""{"name":"Me","text":"<@123>","mentionIds":["123"]}""",JsonSerializerOptions.Web)!;
Check(forged.MentionIds==null && Format(forged,names).MentionIds==null);
var relay=new GameChat();
var request=new Request(session,Guid.NewGuid(),[new("Player","@Wade"),new("Player","@WadeP1999")]);
var resolved=new List<Line>();
await relay.Exchange(request,x=>{resolved.Add(x);return Task.CompletedTask;},now,default,()=>names);
Check(resolved[0].MentionIds==null && resolved[1].MentionIds is ["101"]);
Check(Format(request.Messages[1]).MentionIds==null);
Console.WriteLine("Unique usernames, nicknames, collisions, incomplete directory and role/mention isolation passed.");
const string steam="76561198000000001";
const string picture="https://cdn.discordapp.com/avatars/123/0123456789abcdef0123456789abcdef.png?size=128";
var mixed=JsonSerializer.Deserialize<Request>("""
    {"session":"01a270bf-ddef-870a-8400-000000007730","batch":"01a270bf-e9cd-844f-8400-00000002c432",
     "messages":[{"steamId":"76561198000000001","name":"Probe","text":"Linked"},
                 {"name":"Probe","text":"Unlinked","avatar_url":"https://invalid.example","discordId":"123"}]}
    """,JsonSerializerOptions.Web)!;
var posts=new List<JsonElement>();
bool connected=true;
int lookups=0;
Task<string?> Linked(string id,CancellationToken ct)
{
    lookups++;
    return Task.FromResult<string?>(connected && id==steam ? "123" : null);
}
Task<string?> Profile(ulong id,CancellationToken ct)=>Task.FromResult(id==123 ? picture : null);
async Task SendAvatar(Line x)
{
    var avatar=await ResolveAvatar(x.SteamId,Linked,Profile,default);
    posts.Add(JsonSerializer.SerializeToElement(Payload(x,avatar)));
}
await chat.Exchange(mixed,SendAvatar,now,default);
Check(posts.Count==2 && lookups==1 && posts[0].GetProperty("avatar_url").GetString()==picture);
Check(posts[0].GetProperty("username").GetString()=="Probe" && posts[0].GetProperty("content").GetString()=="Linked");
Check(!posts[1].TryGetProperty("avatar_url",out _) && !posts[0].GetRawText().Contains(steam));
Check(!JsonSerializer.Serialize(new Reply(mixed.Batch,mixed.Messages),JsonSerializerOptions.Web).Contains("steamId"));
Check(await ResolveAvatar("123",Linked,Profile,default)==null && lookups==1);
Check(await ResolveAvatar(steam,Linked,(_,_)=>throw new HttpRequestException(),default)==null);
connected=false;
Check(await ResolveAvatar(steam,Linked,Profile,default)==null);
Console.WriteLine("Linked, unlinked, identical names, invalid IDs, failed lookup and private Steam IDs passed.");
Console.WriteLine("Game chat direction, retries, expiry, sessions, bounds and escaping passed.");
var order=Order([new("3",5),new("1",5),new("2",5),new("4",10)],"1","3");
Check(order.Select(c=>c.Id).SequenceEqual(["1","3","2","4"]));
Check(order.Select(c=>c.Index).SequenceEqual([5,6,7,8]));
Check(Order(order,"1","3").SequenceEqual(order));
Console.WriteLine("Channel positioning and duplicate positions passed.");

var offline=new GameChat();
Task<GamePresence> Down()=>Task.FromResult(GamePresence.Offline);
var line=new Line("Member","hello");
Check(offline.Enqueue(1,now,line,now)==false);
Check(await offline.ShouldRemove(1,now,Down));
Check(!await offline.ShouldRemove(1,now,()=>Task.FromResult(GamePresence.Unknown)));
Check(!await offline.ShouldRemove(1,now,()=>Task.FromResult(GamePresence.Online("Empty",0))));
Check(offline.Enqueue(1,now,line,now)==null);
Check(offline.Enqueue(2,now.AddMinutes(-1),line,now)==null);
Check(!await offline.ShouldRemove(1,now,async ()=>{
    var first=await offline.Exchange(new(session,Guid.NewGuid(),[]),Send,now.AddSeconds(1),default);
    Check(first.Messages.Length==0);
    return GamePresence.Offline;
}));
var received=now.AddSeconds(3);
Check(offline.Enqueue(3,received,line,received)==true);
Check(await offline.ShouldRemove(3,received,Down));
var delivered=await offline.Exchange(new(session,Guid.NewGuid(),[]),Send,now.AddSeconds(2),default);
Check(delivered.Messages.Length==1);
Check(!await offline.ShouldRemove(3,received,Down));
int privateCount=0;
Task Private() { privateCount++; return Task.CompletedTask; }
await offline.Notify(1,now,Private);
await offline.Notify(1,now.AddSeconds(1),Private);
Check(privateCount==1);
await offline.Notify(1,now.AddSeconds(31),Private);
Check(privateCount==2);
Console.WriteLine("Confirmed offline rejection, reconnect, private notice cooldown and retired status matching.");

var pingClock=new PingClock();
var staff=new AdminGameChat(null!,null!,null!,Microsoft.Extensions.Logging.Abstractions.NullLogger<AdminGameChat>.Instance,pingClock);
connected=true;
HashSet<string>? senderRoles=[];
Task<bool> Eligible(AdminGameChat.Post post)=>AdminGameChat.CanPing(post.SteamId,Linked,
    (subject,_)=>Task.FromResult(subject=="123" ? senderRoles : null),"987",default);
var p1=new AdminGameChat.Post("Same","@everyone <@&123>",Guid.NewGuid());
var p2=p1 with {Player=Guid.NewGuid()};
var pings=new List<bool>();
bool authenticated=true;
Task<AdminGameChat.Delivery[]> ExchangeAdmin(Guid id,params AdminGameChat.Post[] posts) =>
    staff.Exchange(session,id,posts,123,(_,ping,_)=>{
        pings.Add(ping);
        return Task.FromResult((ulong)pings.Count);
    },Eligible,actor=>Task.FromResult(authenticated && actor=="42"),default);
bool StaffMessage(ulong id,ulong? target=null) =>
    staff.QueueMessage(id,123,DateTime.UtcNow,42,"Staff","hello",target,DateTime.UtcNow);
var firstAdmin=Guid.NewGuid();
await ExchangeAdmin(firstAdmin,p1,p1);
await ExchangeAdmin(firstAdmin,p1,p1);
await ExchangeAdmin(Guid.NewGuid(),p1,p1);
await ExchangeAdmin(Guid.NewGuid(),p1,p2);
await ExchangeAdmin(Guid.NewGuid(),p1);
Check(pings.SequenceEqual([true,false,false,false,false,false,false]));
Check(StaffMessage(100) && StaffMessage(101,6) && !StaffMessage(102,999));
var dispatch=Guid.NewGuid();
var deliveries=await ExchangeAdmin(dispatch,p1);
Check(!pings.Last() && deliveries.Length==2 && deliveries[0].Target=="" && deliveries[1].Target==p2.Player.ToString());
authenticated=false;
Check((await ExchangeAdmin(dispatch,p1)).Length==0);
Check(StaffMessage(103,1) && (await ExchangeAdmin(Guid.NewGuid())).Length==0);
session=Guid.NewGuid();
await ExchangeAdmin(Guid.NewGuid());
Check(!StaffMessage(104,1));
pingClock.Seconds=299;
await ExchangeAdmin(Guid.NewGuid(),p2);
Check(!pings.Last());
pingClock.Seconds=300;
var linkedPost=p1 with {SteamId=steam};
foreach(var roles in new HashSet<string>?[]{["635885925003690006"],["1212840904394809424"],["987"],null})
{
    senderRoles=roles;
    await ExchangeAdmin(Guid.NewGuid(),linkedPost);
    Check(!pings.Last());
}
senderRoles=["555"];
await ExchangeAdmin(Guid.NewGuid(),linkedPost,p2);
Check(pings.TakeLast(2).SequenceEqual([true,false]));
pingClock.Seconds=600;
var retryAdmin=Guid.NewGuid();
try
{
    await staff.Exchange(session,retryAdmin,[p2],123,(_,ping,_)=>{
        Check(ping);
        throw new HttpRequestException();
    },Eligible,_=>Task.FromResult(true),default);
    throw new Exception("Expected failed webhook");
}
catch(HttpRequestException) {}
await ExchangeAdmin(retryAdmin,p2);
Check(pings.Last());
var adminRequest=JsonSerializer.Deserialize<Request>("""
    {"messages":[],"adminMessages":[
        {"player":"11111111-1111-1111-1111-111111111111","name":"Player_1","text":"hello","steamId":"76561198000000001"},
        {"player":"22222222-2222-2222-2222-222222222222","name":"Player_2","text":"hello","avatar_url":"https://invalid.example"}]}
    """,JsonSerializerOptions.Web)!;
connected=true;
foreach(var entry in adminRequest.AdminMessages!)
{
    var (adminLine,role)=AdminGameChat.FormatPost(entry,false);
    var image=await ResolveAvatar(entry.SteamId,Linked,Profile,default);
    var json=JsonSerializer.SerializeToElement(Payload(adminLine,image,role));
    Check(json.GetProperty("username").GetString()==entry.Name && json.GetProperty("content").GetString()=="hello");
    Check(entry.Name=="Player_1" ? json.GetProperty("avatar_url").GetString()==picture : !json.TryGetProperty("avatar_url",out _));
    Check(!json.GetRawText().Contains(steam) && !json.GetRawText().Contains(entry.Player.ToString()));
}
foreach(var ping in new[]{true,false})
{
    var (adminLine,role)=AdminGameChat.FormatPost(p1,ping);
    var payloadJson=JsonSerializer.SerializeToElement(Payload(adminLine,null,role));
    Check(payloadJson.GetProperty("username").GetString()=="Same" && !adminLine.Text.Contains("Same"));
    Check(adminLine.Text.StartsWith("<@&1212840904394809424> ")==ping && role==(ping ? "1212840904394809424" : null));
    var mentions=payloadJson.GetProperty("allowed_mentions");
    Check(mentions.GetProperty("users").GetArrayLength()==0);
    Check(mentions.GetProperty("parse").GetArrayLength()==0 && mentions.GetProperty("roles").GetArrayLength()==(ping?1:0));
    Check(!payloadJson.GetProperty("content").GetString()!.Contains("<@&123>"));
}
Console.WriteLine("Confirmed Admin authors, linked and legacy posts, five-minute GM cooldown, staff suppression, retries, role revocation, targeted replies, session isolation and mention limits.");

var feedback=System.Threading.Channels.Channel.CreateUnbounded<string>();
Task Feedback(string notice)=>feedback.Writer.WriteAsync(notice).AsTask();
async Task ExpectNotice(string part)
{
    var notice=await feedback.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    Check(notice.Contains(part) && !notice.Contains(steam) && !notice.Contains("private body"));
}
Task Address(ulong id,string raw,params ulong[] mentioned)=>
    staff.Direct(id,123,DateTime.UtcNow,42,"Staff",raw,mentioned,
        (user,_)=>Task.FromResult(user==99 ? steam : null),Feedback,default);
Task<AdminGameChat.Delivery[]> PollDirect(Guid batchId,params AdminGameChat.Receipt[] receipts)=>
    staff.Exchange(session,batchId,[],123,(_,_,_)=>throw new Exception(),Eligible,_=>Task.FromResult(authenticated),default,true,receipts);
authenticated=true;
Check(AdminGameChat.IsAddressed("  @Name hello") && AdminGameChat.IsAddressed("\u200b<@99> body") &&
    !AdminGameChat.IsAddressed("hello @Name"));
await Address(110,"@Name hello");
await ExpectNotice("online");
await PollDirect(Guid.NewGuid());
await Address(111,"<@98> private body",98);
await ExpectNotice("linked");
await Address(112,"<@99> private body");
await ExpectNotice("mention");
await Address(113,"<@&99> private body",99);
await ExpectNotice("mention");
await Address(114,"@everyone private body");
await ExpectNotice("mention");
Check((await PollDirect(Guid.NewGuid())).Length==0);
await Address(115,"<@!99> private body",99);
await Address(115,"<@!99> private body",99);
await Address(116,"@First Last private body");
await Address(117,"@\"First Last\" private body");
var directBatch=Guid.NewGuid();
var directLines=await PollDirect(directBatch,new AdminGameChat.Receipt("115","not_found"));
Check(directLines is [{Id:"115",Text:"private body"},{Id:"116",Target:"name:First Last private body"},
    {Id:"117",Target:"name:\"First Last\" private body"}] && directLines[0].Target=="steam:"+steam);
Check((await PollDirect(directBatch)).SequenceEqual(directLines));
var receiptRequest=JsonSerializer.Deserialize<Request>("""
    {"messages":[],"adminMessages":[],"adminDirect":true,"adminReceipts":[
        {"id":"115","status":"dispatched"},{"id":"116","status":"ambiguous"},{"id":"117","status":"not_found"}]}
    """,JsonSerializerOptions.Web)!;
Check(receiptRequest.AdminDirect && (await PollDirect(Guid.NewGuid(),receiptRequest.AdminReceipts!)).Length==0);
var failures=new[]{await feedback.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)),
    await feedback.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2))};
Check(failures.Any(f=>f.Contains("Multiple")) && failures.Any(f=>f.Contains("No connected")));
await PollDirect(Guid.NewGuid(),receiptRequest.AdminReceipts!);
await Address(118,"@Name private body");
authenticated=false;
Check((await PollDirect(Guid.NewGuid())).Length==0);
authenticated=true;
await Address(119,"@Name private body");
Check((await ExchangeAdmin(Guid.NewGuid())).Length==0);
await ExpectNotice("confirm");
await ExpectNotice("confirm");
await PollDirect(Guid.NewGuid());
await Address(120,"@Name private body");
session=Guid.NewGuid();
Check((await PollDirect(Guid.NewGuid())).Length==0);
await ExpectNotice("confirm");
Check(!feedback.Reader.TryRead(out _) && StaffMessage(121));
Check((await PollDirect(Guid.NewGuid())) is [{Id:null,Target:""}]);
Console.WriteLine("Admin private targeting, link isolation, receipts, retry, role, version and session checks passed.");

sealed class PingClock : TimeProvider
{
    public long Seconds;
    public override long GetTimestamp()=>Seconds*TimestampFrequency;
}
