using System.Text.Json;
using GC.Infrastructure;
using GC.Web;
using Npgsql;

internal static class WarningTests
{
    static string CardText(JsonElement payload,bool ban=false)
    {
        var card=payload.GetProperty("components")[0];
        var text=card.GetProperty("components")[0];
        if(payload.GetProperty("flags").GetInt32()!=1<<15 || payload.TryGetProperty("content",out _) ||
           card.GetProperty("type").GetInt32()!=17 || text.GetProperty("type").GetInt32()!=10 ||
           card.GetProperty("accent_color").GetInt32()!=(ban ? 0xED4245 : 0xF58B32))
            throw new Exception("Expected a red ban or orange warning container.");
        return text.GetProperty("content").GetString()!;
    }

    public static void CheckMentions()
    {
        var ban=new GameWarnings.Automatic(Guid.NewGuid(),true,Guid.NewGuid(),"FoxxyFrost","Moderator",
            "player=1 duration=1800 page=0 reason=test name=FoxxyFrost",DateTime.UtcNow);
        var starter=JsonSerializer.SerializeToElement(ban.Message());
        if(ban.Title!="Ban — FoxxyFrost" || !CardText(starter,true).Contains(ban.Identity.ToString()) ||
           !GameWarnings.MatchesCard(starter,ban.Id) || GameWarnings.MatchesCard(starter,Guid.NewGuid()) ||
           !GameWarnings.LegacyTitle(ban.Title+" — "+ban.Id.ToString("N"),out var key) || key!=ban.Id ||
           GameWarnings.LegacyTitle(ban.Title,out _) || (ban with {Player=ban.Identity.ToString()}).Title!="Ban — Unknown player")
            throw new Exception("Ban title, UID, legacy receipt or retry identity mismatch.");
        Console.WriteLine("Ban title, UID in body, legacy title and repeat-ban recovery passed.");
        var warning=new GameWarnings.Notice(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            "GM @everyone","Player <@333>","Stop @here <@&444>",DateTime.UtcNow);
        foreach(var recipient in new string?[]{"222",null,"","0","222> <@333"})
        {
            var payload=JsonSerializer.SerializeToElement(GameWarnings.Payload(warning,"111",recipient));
            var content=CardText(payload);
            var allowed=payload.GetProperty("allowed_mentions");
            var users=allowed.GetProperty("users").EnumerateArray().Select(x=>x.GetString()).ToArray();
            if(allowed.GetProperty("parse").GetArrayLength()!=0 || !content.Contains("<@111>") ||
                content.Contains("@everyone") || content.Contains("@here") || content.Contains("<@333>") ||
                content.Contains("<@&444>") || content.Contains("<@222>")!=(recipient=="222") ||
                (recipient=="222" ? users is not ["222"] : users.Length!=0))
                throw new Exception("Warning must allow only the linked recipient to ping.");
        }
        Console.WriteLine("Warning recipient-only mentions, unlinked players and injected mentions passed.");
    }

    public static async Task Run(int port,string archive)
    {
        await using var db=Database.Open($"Host=127.0.0.1;Port={port};Username=postgres;Database=warning_test");
        await Database.Migrate(db);
        var server=Guid.NewGuid();
        var gm=Guid.NewGuid();
        var voted=Guid.NewGuid();
        static void Check(bool value,string detail) { if(!value) throw new Exception(detail); }
        async Task Seed(Guid identity,string steam,string discord)
        {
            await using var connection=await db.OpenConnectionAsync();
            await using var tx=await connection.BeginTransactionAsync();
            await SteamAccounts.Observe(connection,tx,server,Guid.NewGuid(),identity.ToString(),steam,default,true);
            await using var command=new NpgsqlCommand("""
                WITH account AS (INSERT INTO gc.users(id) VALUES(gen_random_uuid()) RETURNING id)
                INSERT INTO gc.external_identities(provider,subject,user_id,display_name)
                SELECT 'steam',$1,id,'Server' FROM account UNION ALL SELECT 'discord',$2,id,'Discord' FROM account
                """,connection,tx);
            command.Parameters.AddWithValue(steam);
            command.Parameters.AddWithValue(discord);
            await command.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        await Seed(gm,"76561198000000001","111");
        await Seed(voted,"76561198000000002","222");
        async Task Project(Guid actor,Guid target,bool trusted=true,string result="Warning dispatched.",string[]? actions=null)
        {
            var sessionId=Guid.NewGuid();
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {
                kind="sessionEvents",schemaVersion=1,sessionId,world="Arland",
                startedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),revision=0,closed=false,droppedRecords=0,
                events=(actions ?? ["player-warn | Stop | @everyone | "+result]).Select((detail,i)=>new {sequence=i+1,sessionSeconds=0,type="admin",actor,actorName="Shared",target,targetName="Player",
                    actorKind="player",targetKind="player",actorFaction="",targetFaction="",actorPrefab="",targetPrefab="",
                    actorEntity="",targetEntity="",actorPosition=Array.Empty<int>(),targetPosition=Array.Empty<int>(),
                    weapon="",projectile="",magazine="",detail,
                    reportedDamage=0,damageType=-1,relation=0,distanceMetres=-1,deathCause="",creditSource="",damageEventSequence=0})
            });
            Check(await Intake.Receive(db,archive,server,"session",sessionId,0,bytes,default,trusted),"receipt");
            Check(await MissionProjection.ProjectNext(db,archive,default),"projection");
            await using var check=db.CreateCommand("SELECT status FROM gc.ingest_receipts WHERE recording_id=$1");
            check.Parameters.AddWithValue(sessionId);
            Check(await check.ExecuteScalarAsync() as string=="projected","session contract");
        }
        int sent=0,checks=0;
        HashSet<string>? mine=["gm"];
        Task<HashSet<string>?> Roles(string id,CancellationToken _)
        {
            checks++;
            return Task.FromResult(id=="111" ? mine : new HashSet<string>{"admin","voted"});
        }
        Task<string?> Post(GameWarnings.Notice warning,string sender,string? recipient,CancellationToken _)
        {
            Check(sender=="111" && recipient=="222" && warning.Sender==gm && warning.Recipient==voted,"identity");
            Check(warning.Reason=="Stop | @everyone","reason with separator");
            var payload=JsonSerializer.SerializeToElement(GameWarnings.Payload(warning,sender,recipient));
            var text=CardText(payload);
            Check(text.Contains("Player (<@222>)") && !text.Contains("@everyone") &&
                payload.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength()==0 &&
                payload.GetProperty("allowed_mentions").GetProperty("users").GetArrayLength()==1 &&
                payload.GetProperty("allowed_mentions").GetProperty("users")[0].GetString()=="222","safe recipient");
            sent++;
            return Task.FromResult<string?>("999");
        }
        Task<bool> Deliver()=>GameWarnings.Deliver(db,"gm",Roles,Post,default);
        await Project(gm,voted,false);
        await Project(gm,voted,true,"Admin login required.");
        Check(!await Deliver() && checks==0,"imports or rejection");
        await Project(voted,gm);
        Check(await Deliver() && checks==1 && sent==0,"voted admin cannot use recipient's GM role");
        await Project(gm,voted);
        Check(await Deliver() && !await Deliver() && sent==1,"GM exactly once");
        mine=["admin"];
        await Project(gm,voted);
        Check(await Deliver() && sent==1,"revoked GM");
        mine=null;
        await Project(gm,voted);
        Check(await Deliver() && sent==1,"role service unavailable");
        await Project(Guid.NewGuid(),gm);
        Check(await Deliver() && checks==4 && sent==1,"unlinked admin");
        Console.WriteLine("Warning delivery passed for GM, voted admin, revoked role, unavailable roles, unknown actor, import, rejection and duplicate.");
        string context=$"player=5 identity={gm} duration=0 page=0 reason=Grief | @everyone name=Player expiresAt=0 requestId=2";
        string kick=$"player-kick | {context} | dispatched-player-kick";
        string ban=$"player-ban | operation=3 actorIdentity={voted} identity={gm} request=2 | applied apiCode=0 currentAdmin=1";
        var delivered=new List<GameWarnings.Automatic>();
        Task<bool> Next()=>GameWarnings.DeliverAutomatic(db,(entry,_)=>{
            delivered.Add(entry);
            return Task.FromResult<string?>("888");
        },default);
        await Project(voted,gm,false,actions:[kick,ban]);
        await Project(voted,gm,actions:[$"player-kick | {context} | rejected-stale-player",
            $"player-ban | {context} | pending-ban-operation=1",ban.Replace("applied","failed-ban-service"),
            ban.Replace("player-ban","player-unban")]);
        Check(!await Next(),"No imported, rejected, pending, failed or unban notice");
        await Project(voted,gm,actions:[kick,$"player-ban | {context} | pending-ban-operation=3",ban]);
        Check(await Next() && await Next() && !await Next() && delivered.Count==2,"one delivery per action");
        Check(delivered.Count(n=>n.Ban)==1,"ban must not warn");
        foreach(var item in delivered)
        {
            var body=JsonSerializer.SerializeToElement(item.Message());
            string text=CardText(body,item.Ban);
            var users=body.GetProperty("allowed_mentions").GetProperty("users");
            Check(text.Contains("Player (<@111>)") && users.GetArrayLength()==1 && users[0].GetString()=="111","only target may ping");
            Check(text.Contains(gm.ToString()) && text.Contains("Grief") && !text.Contains("@everyone") &&
                body.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength()==0,"identity and safe reason");
            Check(item.Ban==text.Contains("Permanent") && item.Ban!=text.Contains("Player warning"),"route content");
        }
        var unknown=Guid.NewGuid();
        await Project(gm,unknown,actions:[kick.Replace(gm.ToString(),unknown.ToString())]);
        Check(await Next(),"unlinked kick still posted");
        var fallback=JsonSerializer.SerializeToElement(delivered.Last().Message());
        Check(!CardText(fallback).Contains("<@") && fallback.GetProperty("allowed_mentions").GetProperty("users").GetArrayLength()==0,
            "same display name must not ping another account");
        await Project(gm,gm,actions:[kick]);
        Check(await Next() && delivered.Last().Recipient=="111","self-kick still mentions target");
        var latest=JsonSerializer.SerializeToElement(await GameWarnings.LatestRecipients(db,default));
        Check(latest.GetArrayLength()==2 && latest.EnumerateArray().All(x=>x.GetProperty("linked").GetBoolean()),"live lookup diagnostics");
        Console.WriteLine("Automatic kick warnings and confirmed ban threads passed.");
    }
}
