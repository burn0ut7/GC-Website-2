using System.Text.Json;
using GC.Infrastructure;
using GC.Web;
using Npgsql;

internal static class WarningTests
{
    public static void CheckMentions()
    {
        var warning=new GameWarnings.Notice(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            "GM @everyone","Player <@333>","Stop @here <@&444>",DateTime.UtcNow);
        foreach(var recipient in new string?[]{"222",null,"","0","222> <@333"})
        {
            var payload=JsonSerializer.SerializeToElement(GameWarnings.Payload(warning,"111",recipient));
            var content=payload.GetProperty("content").GetString()!;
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
        async Task Project(Guid actor,Guid target,bool trusted=true,string result="Warning dispatched.")
        {
            var sessionId=Guid.NewGuid();
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {
                kind="sessionEvents",schemaVersion=1,sessionId,world="Arland",
                startedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),revision=0,closed=false,droppedRecords=0,
                events=new[]{new {sequence=1,sessionSeconds=0,type="admin",actor,actorName="Shared",target,targetName="Player",
                    actorKind="player",targetKind="player",actorFaction="",targetFaction="",actorPrefab="",targetPrefab="",
                    actorEntity="",targetEntity="",actorPosition=Array.Empty<int>(),targetPosition=Array.Empty<int>(),
                    weapon="",projectile="",magazine="",detail="player-warn | Stop | @everyone | "+result,
                    reportedDamage=0,damageType=-1,relation=0,distanceMetres=-1,deathCause="",creditSource="",damageEventSequence=0}}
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
            var text=payload.GetProperty("content").GetString()!;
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
    }
}
