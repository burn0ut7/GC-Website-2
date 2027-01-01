using System.Net;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

internal static class PlayerStatisticsChecks
{
    internal static async Task Run(HttpClient guest,HttpClient owner,HttpClient other,HttpClient staff,
        NpgsqlDataSource db,Func<string,Task> sql)
    {
        const string id="66666666-6666-6666-6666-666666666666";
        const string profile="/api/account/game/player?identity="+id;
        const string history="/api/account/game/player/sessions?identity="+id;
        var server=Guid.NewGuid();
        var mission=Guid.NewGuid();
        static void Check(bool condition,string reason)
        {
            if(!condition) throw new Exception("Player stats: "+reason);
        }
        await sql($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            VALUES ('{{{server}}}','{{{mission}}}','stats',0,'{}','Everon',500,false,true,0),
                ('{{{server}}}','{{{mission}}}','stats',1,'{}','Everon',500,true,true,0),
                ('{{{server}}}','{{{mission}}}','history',2,'{"missionName":"Operation Range","outcome":"Draw"}','Everon',485,true,true,0);
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details)
            VALUES ('{{{server}}}','{{{mission}}}',1,'{{{id}}}','Eagle','{"kills":5,"shots":89,"playSeconds":700}',
                '{"roles":[{"prefab":"rifle.et","name":"Rifleman","selections":2,"seconds":690}],
                  "assignments":[{"faction":"US","fromSeconds":0,"untilSeconds":300,"playSeconds":300,
                    "ammo":[{"weapon":"a.et","magazine":"m","projectile":"p","rounds":45}],
                    "service":{"version":3,"firstKill":true,"confirmedRevives":2,"enemyPlayerKills":3,"longestKillStreak":3,"killAssists":1,"friendlyBandages":2,
                    "longestPlayerShotMetres":755.7,"longestPlayerShotWeapon":"a.et","longestPlayerKillMetres":756,
                    "weaponKills":[{"weapon":"a.et","players":2,"ai":1}],"patients":[{"identity":"private-patient","treatments":3}]}},
                    {"faction":"US","fromSeconds":300,"untilSeconds":700,"playSeconds":400,
                    "ammo":[{"weapon":"a.et","magazine":"m","projectile":"p","rounds":44}],
                    "service":{"version":3,"firstKill":true,"confirmedRevives":1,"enemyPlayerKills":1,"longestKillStreak":2,"aiKillAssists":2,"friendlySaline":1,
                    "longestPlayerShotMetres":40,"longestPlayerShotWeapon":"b.et","endState":"conscious",
                    "weaponKills":[{"weapon":"a.et","players":1,"ai":0}],"patientsIncomplete":true,
                    "patients":[{"identity":"private-patient","treatments":1}]}}]}');
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            VALUES ('{{{server}}}','{{{mission}}}','session',2,'{}','Everon',470,true,false,3);
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail) VALUES
                ('{{{server}}}','{{{mission}}}',1,38,'damage','{{{id}}}','a','{"hitRegion":"head"}'),
                ('{{{server}}}','{{{mission}}}',2,41,'damage','a','{{{id}}}','{"hitRegion":"leftArm"}'),
                ('{{{server}}}','{{{mission}}}',3,45,'damage','a','third','{"hitRegion":"head"}');
            WITH earlier AS (
                INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
                SELECT '{{{server}}}',gen_random_uuid(),'stats',0,'{}','Arland',n,n<>2,true,0 FROM generate_series(1,52) n
                RETURNING *
            )
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details)
            SELECT server_id,mission_id,0,'{{{id}}}','Eagle','{"kills":1}',CASE started_at
                WHEN 1 THEN '{"assignments":[{"service":{"version":1,"enemyAIKills":3,"headshotKills":100}}]}'::jsonb
                WHEN 2 THEN '{"assignments":[{"service":{"version":2,"endState":"dead","patients":[{"identity":"private-patient"}]}}]}'::jsonb
                WHEN 3 THEN '{"assignments":[{"service":{"version":3,"recoveries":2,"unconsciousTreatments":1}}]}'::jsonb
                WHEN 4 THEN '{"assignments":[{"service":{"version":3,"confirmedRevives":0}}]}'::jsonb
                ELSE NULL END FROM earlier;
            """);
        async Task<JsonElement> Get(HttpClient client,string path)
        {
            using var response=await client.GetAsync(path);
            Check(response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore==true,path+" "+response.StatusCode);
            var text=await response.Content.ReadAsStringAsync();
            Check(!text.Contains("private-patient"),"patient exposed");
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        Check((await guest.GetAsync(profile)).StatusCode==HttpStatusCode.Unauthorized,"guest");
        Check((await other.GetAsync(profile)).StatusCode==HttpStatusCode.Forbidden,"wrong player");
        Check((await owner.GetAsync(profile+"&since=400&before=400")).StatusCode==HttpStatusCode.BadRequest,"empty range");
        Check((await owner.GetAsync(profile+"&server="+server)).StatusCode==HttpStatusCode.BadRequest,"unpaired scope");
        Check((await owner.GetAsync(history+"&sort=unknown")).StatusCode==HttpStatusCode.BadRequest,"sort");
        var p=await Get(owner,profile);
        var s=p.GetProperty("service");
        Check(p.GetProperty("sessions").GetInt32()==53 && p.GetProperty("totals").GetProperty("kills").GetInt32()==57 &&
            s.GetProperty("enemyPlayerKills").GetInt32()==4 && s.GetProperty("enemyAIKills").GetInt32()==3,"revisions or relations");
        Check(s.GetProperty("firstKill").GetInt32()==1 && s.GetProperty("longestKillStreak").GetInt32()==3 &&
            s.GetProperty("patients").GetInt32()==1 && s.GetProperty("headshotKills").GetInt32()==0,"service semantics");
        Check(p.GetProperty("coverage").GetProperty("patientsIncomplete").GetBoolean() &&
            p.GetProperty("endings").GetProperty("dead").GetInt32()==0 &&
            p.GetProperty("endings").GetProperty("conscious").GetInt32()==1,"coverage");
        var shot=p.GetProperty("bests").GetProperty("longestPlayerShotMetres");
        Check(shot.GetProperty("value").GetDouble()==755.7 && shot.GetProperty("weapon").GetString()=="a.et" &&
            shot.GetProperty("match").GetProperty("session").GetGuid()==mission,"record provenance");
        var chart=p.GetProperty("recent")[0];
        Check(chart.GetProperty("longest").GetInt32()==756 && chart.GetProperty("treatments").GetInt32()==3 &&
            chart.GetProperty("assists").GetInt32()==3 && chart.GetProperty("players").GetInt32()==4,"recent mission breakdown");
        Check(s.GetProperty("confirmedRevives").GetInt32()==3 && chart.GetProperty("confirmedRevives").GetInt32()==3,"revive credit across assignments");
        var missing=await Get(owner,profile+"&since=3&before=4");
        var zero=await Get(owner,profile+"&since=4&before=5");
        Check(!missing.GetProperty("service").TryGetProperty("confirmedRevives",out _) &&
            zero.GetProperty("service").GetProperty("confirmedRevives").GetInt32()==0,"missing or measured revives");
        var weapon=p.GetProperty("weapons")[0];
        Check(weapon.GetProperty("players").GetInt32()==3 && weapon.GetProperty("ammo")[0].GetProperty("rounds").GetInt32()==89,"weapon merge");
        var old=await Get(owner,profile+"&before=2");
        Check(!old.GetProperty("service").TryGetProperty("headshotKills",out _) &&
            !old.GetProperty("service").TryGetProperty("matchDeaths",out _),"legacy values fabricated");
        var page=await Get(owner,history+"&compact=true&sort=date");
        Check(page.GetProperty("nextOffset").GetInt32()==50 && page.GetProperty("sessions")[0].GetProperty("details").ValueKind==JsonValueKind.Null,"paging");
        Check((await Get(owner,history+"&offset=50")).GetProperty("sessions").GetArrayLength()==3,"page 2");
        Check((await Get(owner,history+"&search=range&since=500")).GetProperty("sessions").GetArrayLength()==1,"search");
        Check(!JsonSerializer.Serialize(await Missions.Players(db,server,mission,null,default)).Contains("private-patient"),"session disclosure");
        var scoped=await Get(staff,$"/api/admin/game/player?identity={id}&server={server}&session={mission}");
        Check(scoped.GetProperty("assignments").GetArrayLength()==2 && scoped.GetProperty("sessions").GetInt32()==1,"mission scope");
        var ownPage=await owner.GetAsync("/account/player");
        Check(ownPage.Headers.Location?.OriginalString=="/account/player?identity="+id ||
            ownPage.RequestMessage?.RequestUri?.PathAndQuery=="/account/player?identity="+id,"own profile link");
        Check((await owner.GetStringAsync("/api/navigation")).Contains("/account/player") &&
            !(await guest.GetStringAsync("/api/navigation")).Contains("/account/player"),"signed-in navigation");
        Check((await owner.GetStringAsync("/account/player?identity="+id)).Contains("/player.mjs") &&
            !(await staff.GetStringAsync("/players")).Contains("data-write="),"page or write access");
        var log=scoped.GetProperty("log");
        Check(log.GetProperty("regions").GetProperty("head").GetProperty("dealt").GetInt32()==1 &&
            log.GetProperty("regions").GetProperty("leftArm").GetProperty("received").GetInt32()==1 &&
            log.GetProperty("stream").GetProperty("dropped").GetInt32()==3 &&
            !log.GetProperty("stream").GetProperty("continuous").GetBoolean() && p.GetProperty("log").ValueKind==JsonValueKind.Null,
            "mission damage or stream coverage");
        // Two listed scenarios share the path "path" in the catalog fixture.
        // A conflicting or ambiguous key must not silently open the wrong mission.
        async Task<Guid?> Catalog(string scenario,string world)
        {
            await sql($"""
                UPDATE gc.mission_batches SET header=json_build_object('scenarioResource','{scenario}')::text,world='{world}'
                WHERE server_id='{server}' AND mission_id='{mission}' AND stream='history'
                """);
            var rows=(await Get(owner,history+"&compact=true&since=500")).GetProperty("sessions");
            var catalog=rows[0].GetProperty("catalogId");
            return catalog.ValueKind==JsonValueKind.Null ? null : catalog.GetGuid();
        }
        const string world="{2222AAAA1111AAAA}Worlds/Birch.ent";
        var birch=Guid.Parse("11111111-1111-1111-1111-111111111111");
        Check(await Catalog("",world)==birch,"world GUID");
        Check(await Catalog("path",world)==null,"ambiguous scenario paths");
        Check(await Catalog("{FF00FF00FF00FF00}path",world)==null,"unknown scenario GUID precedence");
        Check(await Catalog("{1111AAAA2222AAAA}path","{2222AAAA1111CCCC}Other.ent")==birch,"scenario precedence");
        await sql($"DELETE FROM gc.session_events WHERE server_id='{server}'; DELETE FROM gc.mission_players WHERE server_id='{server}'; DELETE FROM gc.mission_batches WHERE server_id='{server}'");
        Console.WriteLine("PASS private player profile, service versions, records, mission history and patient redaction");
    }
}
