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
                ('{{{server}}}','{{{mission}}}','history',2,'{"connectedPlayers":2,"phases":[{"phase":"GAME"}],"missionName":"Operation Range","outcome":"Draw"}','Everon',485,true,true,0);
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details)
            VALUES ('{{{server}}}','{{{mission}}}',1,'{{{id}}}','Eagle','{"kills":5,"shots":89,"playSeconds":700}',
                '{"roles":[{"prefab":"rifle.et","name":"Rifleman","selections":2,"seconds":690}],
                  "assignments":[{"faction":"US","fromSeconds":0,"untilSeconds":300,"playSeconds":300,
                    "ammo":[{"weapon":"a.et","magazine":"m","projectile":"p","rounds":45}],
                    "service":{"version":3,"firstKill":true,"confirmedRevives":2,"enemyPlayerKills":3,"matchDeaths":2,"deathsToEnemyPlayers":1,"longestKillStreak":3,"killAssists":1,"friendlyBandages":2,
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
        await sql(ReportedFixtures.Posted(server));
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
        using var guestMenu=JsonDocument.Parse(await guest.GetStringAsync("/api/navigation"));
        Check(guestMenu.RootElement[0].GetProperty("label").GetString()=="Sign in" &&
            guestMenu.RootElement.EnumerateArray().Select(p=>p.GetProperty("href").GetString()).SequenceEqual(
                new[]{"/account.html","/events","/server-mods","/aar","/media","/donations.html"}),"guest navigation");
        Check((await owner.GetStringAsync("/account/player?identity="+id)).Contains("/player.mjs") &&
            !(await staff.GetStringAsync("/players")).Contains("data-write="),"page or write access");
        const string publicGame="/api/session-data/game";
        var guestPage=await guest.GetStringAsync("/players");
        var ownBoard=await owner.GetStringAsync("/players?view=leaderboard");
        Check(guestPage.Contains("data-public=\"true\"") && !guestPage.Contains("data-write=") &&
            !guestPage.Contains("data-self=") && ownBoard.Contains($"data-self=\"{id}\""),"directory audience and personal rank");
        var directory=await Get(guest,publicGame+"/players?search=Eagle");
        var listed=directory.GetProperty("players").EnumerateArray().Single(r=>r.GetProperty("identity").GetString()==id);
        Check(listed.GetProperty("sessions").GetInt32()==53 && listed.TryGetProperty("status",out _) &&
            !listed.TryGetProperty("linked",out _) && !listed.TryGetProperty("currentSeconds",out _) &&
            !listed.TryGetProperty("lifetimeEligible",out _) && !listed.TryGetProperty("votingSeconds",out _),"safe directory fields");
        Check((await guest.GetAsync(publicGame+"/players?sort=eligibleSeconds")).StatusCode==HttpStatusCode.BadRequest &&
            (await guest.GetAsync(publicGame+"/leaderboard?since=4&before=4")).StatusCode==HttpStatusCode.BadRequest,
            "private sorting and bad date range");
        var publicPlayer=await Get(guest,publicGame+"/player?identity="+id);
        Check(publicPlayer.GetProperty("accountName").ValueKind==JsonValueKind.Null &&
            publicPlayer.GetProperty("service").GetRawText()==s.GetRawText(),"same public gameplay, no linked name");
        var publicHistory=await Get(guest,publicGame+"/player/sessions?identity="+id+"&compact=false");
        Check(publicHistory.GetProperty("sessions").EnumerateArray().All(row=>row.GetProperty("details").ValueKind==JsonValueKind.Null),
            "public history cannot request assignment details");
        foreach (var path in new[]{"player/records","player/roles","player/media","participation"})
            Check(!(await guest.GetAsync(publicGame+"/"+path+"?identity="+id)).IsSuccessStatusCode,"private "+path);
        Check((await guest.GetAsync("/api/admin/game/players")).StatusCode==HttpStatusCode.Unauthorized,
            "anonymous reader cannot fetch the staff directory");
        var rankings=await Get(guest,publicGame+"/leaderboard");
        var eagle=rankings.GetProperty("players").EnumerateArray().Single(r=>r.GetProperty("identity").GetString()==id);
        var measures=eagle.GetProperty("ratios");
        Check(eagle.GetProperty("service").GetRawText()==s.GetRawText() && !eagle.TryGetProperty("accountName",out _) &&
            !eagle.TryGetProperty("assignments",out _) && !eagle.TryGetProperty("recent",out _) &&
            eagle.GetProperty("bests").GetProperty("longestPlayerKillMetres").GetProperty("value").GetInt32()==756 &&
            eagle.GetProperty("weapons")[0].GetProperty("rounds").GetInt32()==89 &&
            eagle.GetProperty("ammunition")[0].GetProperty("rounds").GetInt32()==89 &&
            eagle.GetProperty("roles")[0].GetProperty("seconds").GetInt32()==690,"public leaderboard profile parity");
        Check(measures.GetProperty("missions").GetInt32()==3 && measures.GetProperty("deathless").GetInt32()==2 &&
            measures.GetRawText()==p.GetProperty("ratios").GetRawText() && measures.GetProperty("players").GetInt32()==4 &&
            measures.GetProperty("ai").GetInt32()==0 && measures.GetProperty("deaths").GetInt32()==2 &&
            measures.GetProperty("playerDeaths").GetInt32()==1,"matched K/D coverage excludes old and unfinished missions");
        using(var request=new HttpRequestMessage(HttpMethod.Get,publicGame+"/leaderboard?since=500&before=501"))
        {
            request.Headers.AcceptEncoding.ParseAdd("gzip");
            using var response=await guest.SendAsync(request);
            Check(response.Content.Headers.ContentEncoding.Contains("gzip"),"compressed standings");
            await using var stream=new System.IO.Compression.GZipStream(await response.Content.ReadAsStreamAsync(),System.IO.Compression.CompressionMode.Decompress);
            var selected=(await JsonSerializer.DeserializeAsync<JsonElement>(stream)).GetProperty("players").EnumerateArray()
                .Single(row=>row.GetProperty("identity").GetString()==id);
            Check(selected.GetProperty("sessions").GetInt32()==1 && selected.GetProperty("service").GetProperty("patients").GetInt32()==1,
                "date window and distinct patients");
        }
        var reportPath=$"/api/session-data/game/sessions/{server}/{mission}";
        var report=await Get(guest,reportPath+"?report=true");
        var board=report.GetProperty("scoreboard");
        var score=board.GetProperty("players")[0];
        Check(!report.GetProperty("profiles").GetBoolean() && !report.GetProperty("adminEvents").GetBoolean() &&
            report.GetProperty("profileIdentities").GetArrayLength()==0 && score.GetProperty("service").GetProperty("enemyPlayerKills").GetInt32()==4 &&
            score.GetProperty("bests").GetProperty("longestPlayerKillMetres").GetProperty("value").GetInt32()==756 &&
            board.GetProperty("patients").GetInt32()==1 && !score.TryGetProperty("assignments",out _),"public scoreboard");
        var missionPlayer=await Get(guest,reportPath+"/player?identity="+id);
        Check(missionPlayer.GetProperty("sessions").GetInt32()==1 && missionPlayer.GetProperty("accountName").ValueKind==JsonValueKind.Null &&
            missionPlayer.GetProperty("service").GetProperty("confirmedRevives").GetInt32()==3,"public report scope");
        Check((await guest.GetAsync(reportPath+"/player?identity=unrelated")).StatusCode==HttpStatusCode.NotFound &&
            (await guest.GetAsync(reportPath+"/player")).StatusCode==HttpStatusCode.BadRequest,"require a participant");
        var eventsPath=$"/api/session-data/missions/{server}/{mission}/events";
        var filtered=await Get(guest,eventsPath+"?identity="+id+"&fromSeconds=38&beforeSeconds=41&search=head");
        Check(filtered.GetProperty("events").GetArrayLength()==1 && (await Get(guest,eventsPath+"?identity="+id+"&search=absent"))
            .GetProperty("events").GetArrayLength()==0,"timeline player, range and search");
        Check((await guest.GetAsync(eventsPath+"?fromSeconds=50&beforeSeconds=10")).StatusCode==HttpStatusCode.BadRequest,"invalid timeline range");
        await sql($$$"""
            INSERT INTO gc.mission_players(server_id,mission_id,revision,identity,name,counters,details)
            VALUES ('{{{server}}}','{{{mission}}}',1,'second-medic','Medic','{}',
                '{"assignments":[{"service":{"version":2,"patients":[{"identity":"private-patient","treatments":1}]}}]}');
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
            VALUES ('{{{server}}}','{{{mission}}}',4,54,'admin','{{{id}}}','a','{"detail":"hidden-action"}');
            """);
        var medics=(await Get(guest,reportPath+"?report=true")).GetProperty("scoreboard");
        Check(medics.GetProperty("patients").GetInt32()==1 && medics.GetProperty("players").GetArrayLength()==2 &&
            medics.GetProperty("players").EnumerateArray().All(m=>m.GetProperty("service").GetProperty("patients").GetInt32()==1) &&
            !medics.ToString().Contains("private-patient"),"distinct patients across medical teams");
        Check((await Get(guest,eventsPath+"?search=hidden-action&type=admin")).GetProperty("events").GetArrayLength()==0,
            "private events cannot be recovered by search");
        var publicActivity=await Get(guest,publicGame+"/player/activity?identity="+id+"&kind=all");
        Check(!publicActivity.ToString().Contains("hidden-action") && publicActivity.GetProperty("events").GetArrayLength()==2,
            "no administrative activity on a public profile");
        var activity="/api/account/game/player/activity?identity="+id;
        Check((await other.GetAsync(activity)).StatusCode==HttpStatusCode.Forbidden &&
            (await owner.GetAsync(activity+"&kind=admin")).StatusCode==HttpStatusCode.BadRequest &&
            (await owner.GetAsync(activity+"&cursor=garbage")).StatusCode==HttpStatusCode.BadRequest,"scoped activity filters");
        Check((await Get(owner,activity+"&kind=all&before=500")).GetProperty("events").GetArrayLength()==0 &&
            (await Get(guest,reportPath+"/player/activity?identity="+id+"&kind=all")).GetProperty("events").GetArrayLength()==2 &&
            (await Get(guest,reportPath+"/player/activity?identity=third&kind=all")).GetProperty("events").GetArrayLength()==0,
            "activity respects time period, public roster scope and restricted events");
        await sql($$$"""
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
            SELECT '{{{server}}}','{{{mission}}}',n,n,'damage','{{{id}}}','ai:345',
              '{"damageType":3,"reportedDamage":12,"targetKind":"ai","hitRegion":"upperTorso"}'
            FROM generate_series(5,32) n;
            """);
        var first=await Get(owner,activity+"&kind=dealt");
        var second=await Get(owner,activity+"&kind=dealt&cursor="+first.GetProperty("next").GetString());
        var pages=first.GetProperty("events").EnumerateArray().Concat(second.GetProperty("events").EnumerateArray()).ToArray();
        Check(first.GetProperty("events").GetArrayLength()==25 && second.GetProperty("events").GetArrayLength()==3 &&
            pages.Select(e=>e.GetProperty("sequence").GetInt32()).SequenceEqual(Enumerable.Range(5,28).Reverse()) &&
            pages.All(e=>e.GetProperty("region").GetString()=="upperTorso"),"chronological hit activity pagination");
        var log=scoped.GetProperty("log");
        Check(log.GetProperty("regions").GetProperty("head").GetProperty("dealt").GetInt32()==1 &&
            log.GetProperty("regions").GetProperty("leftArm").GetProperty("received").GetInt32()==1 &&
            log.GetProperty("stream").GetProperty("dropped").GetInt32()==3 &&
            !log.GetProperty("stream").GetProperty("continuous").GetBoolean() && p.GetProperty("log").ValueKind==JsonValueKind.Null,
            "mission damage or stream coverage");
        var url=publicGame+"/player/gm-events?identity="+id;
        const string ownGm="/api/account/game/player/gm-events?identity="+id;
        const string staffGm="/api/admin/game/player/gm-events?identity="+id;
        var absent=(await Get(guest,publicGame+"/player?identity="+id)).GetProperty("sections");
        Check(!absent.GetProperty("gmEvents").GetBoolean() && !absent.GetProperty("records").GetBoolean() &&
            absent.GetProperty("mediaCreator").ValueKind==JsonValueKind.Null,"empty and private sections stay hidden");
        var noSlot=Guid.NewGuid();
        const string editor="abcdef01-1223-4567-89ab-cdef01234567";
        const string guild="111111111111111111";
        await sql($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            VALUES ('{{{server}}}','{{{mission}}}','session',3,'{}','Everon',470,true,true,0),
                ('{{{server}}}','{{{noSlot}}}','session',1,'{}','Arland',600,true,true,0);
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
            VALUES
              ('{{{server}}}','{{{mission}}}',33,55,'admin','{{{id}}}','','{"detail":"auto-admin | grant | accepted"}'),
              ('{{{server}}}','{{{mission}}}',34,56,'admin','{{{id}}}','','{"detail":"chat-pm | private-patient | applied","adminVisible":true}'),
              ('{{{server}}}','{{{mission}}}',35,57,'admin','{{{id}}}','','{"detail":"gm-spawn | entity=[prefab={1234567890ABCDEF}Vehicles/BTR_70.et] pos=private-patient | applied","adminVisible":false}'),
              ('{{{server}}}','{{{mission}}}',36,58.25,'admin','{{{id}}}','second-medic','{"detail":"gm-move | private-patient | rejected-not-logged-in","target":"second-medic"}'),
              ('{{{server}}}','{{{mission}}}',37,59,'admin','{{{id}}}','','{"detail":"gm-delete | private-patient | failed","targetName":"identity=private-patient"}'),
              ('{{{server}}}','{{{mission}}}',38,60,'admin','{{{id}}}','','{"detail":"game-master | EDIT | dispatched"}'),
              ('{{{server}}}','{{{mission}}}',39,61,'admin','{{{id}}}','second-medic','{"detail":"player-warn | private-patient | Warning dispatched.","targetName":"Medic"}'),
              ('{{{server}}}','{{{noSlot}}}',1,1,'admin','{{{id}}}','{{{id}}}','{"detail":"gm-enter | mode=EDIT | applied","actorName":"Eagle","targetName":"Eagle"}'),
              ('{{{server}}}','{{{noSlot}}}',2,2,'admin','{{{editor.ToUpperInvariant()}}}','{{{id}}}','{"detail":"gm-teleport | location=private-patient | applied","actorName":"Controller","targetName":"Eagle"}'),
              ('{{{server}}}','{{{noSlot}}}',3,3,'admin','','{{{id}}}','{"detail":"gm-heal | unknown | applied","actorName":"Eagle"}');
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
            SELECT '{{{server}}}','{{{mission}}}',n,62,'admin','{{{id}}}','','{"detail":"gm-heal | count=1 | applied","targetName":"Rifleman"}'
            FROM generate_series(40,80) n;
            INSERT INTO gc.admin_action_channel(guild,channel) VALUES ('{{{guild}}}','222222222222222222');
            INSERT INTO gc.admin_action_posts(source_key,origin,actor,action,target,message_id)
            VALUES ('game/{{{server}}}/{{{mission}}}/35','Game','Eagle','gm-spawn','BTR 70','333333333333333333');
            INSERT INTO gc.player_records(identity,author,author_name,kind,admin_only,message)
            SELECT '{{{id}}}',id,'Staff','note',true,'private-patient' FROM gc.users LIMIT 1;
            """);
        await sql(ReportedFixtures.Posted(server));
        var gmSections=(await Get(owner,profile)).GetProperty("sections");
        Check(gmSections.GetProperty("gmEvents").GetBoolean() && !gmSections.GetProperty("records").GetBoolean() &&
            gmSections.GetProperty("mediaCreator").ValueKind==JsonValueKind.String &&
            (await Get(staff,"/api/admin/game/player?identity="+id)).GetProperty("sections").GetProperty("records").GetBoolean(),
            "staff notes and media visibility");
        Check(!(await Get(guest,publicGame+"/player?identity=second-medic")).GetProperty("sections").GetProperty("gmEvents").GetBoolean()
            && !(await Get(owner,profile+"&before=527")).GetProperty("sections").GetProperty("gmEvents").GetBoolean(),
            "target, routine access and chat are not GM actions");
        var onlyEditor=await Get(guest,publicGame+"/player?identity="+editor);
        Check(onlyEditor.GetProperty("name").GetString()=="Controller" && onlyEditor.GetProperty("sessions").GetInt32()==0 &&
            onlyEditor.GetProperty("sections").GetProperty("gmEvents").GetBoolean(),"GM without a player slot or stats row");
        var firstGm=await Get(guest,url);
        var nextGm=await Get(guest,url+"&cursor="+firstGm.GetProperty("next").GetString());
        var allActions=firstGm.GetProperty("events").EnumerateArray().Concat(nextGm.GetProperty("events").EnumerateArray()).ToArray();
        JsonElement Action(string code)=>allActions.Single(e=>e.GetProperty("action").GetString()==code);
        Check(firstGm.GetProperty("total").GetInt32()==47 && firstGm.GetProperty("missions").GetInt32()==2 &&
            firstGm.GetProperty("events").GetArrayLength()==40 && firstGm.GetProperty("blocked").GetInt32()==1 &&
            firstGm.GetProperty("actions").GetProperty("gm-heal").GetInt32()==41 && allActions.Length==47 &&
            allActions.Skip(1).Select(r=>r.GetProperty("sequence").GetInt32()).SequenceEqual(Enumerable.Range(35,46).Reverse()),
            "stable GM pagination with tied clocks, repeated batches and multiple missions");
        var moved=Action("gm-move");
        Check(moved.GetProperty("target").GetString()=="Medic" && moved.GetProperty("mission").GetString()=="Operation Range" &&
            moved.GetProperty("occurredAt").GetInt64()==528250 && moved.GetProperty("seconds").GetDouble()==58.25 &&
            moved.GetProperty("outcome").GetString()=="blocked" && Action("gm-delete").GetProperty("outcome").GetString()=="failed" &&
            Action("game-master").GetProperty("outcome").GetString()=="requested" && Action("gm-spawn").GetProperty("target").GetString()=="BTR 70" &&
            Action("gm-enter").GetProperty("target").ValueKind==JsonValueKind.Null &&
            Action("player-warn").GetProperty("target").ValueKind==JsonValueKind.Null &&
            !firstGm.GetProperty("audit").GetBoolean() && allActions.All(r=>r.GetProperty("discord").ValueKind==JsonValueKind.Null),
            "GM results, clock, target names, legacy prefabs and private Discord links");
        var applied=await Get(owner,ownGm+"&action=gm-heal&outcome=applied&search=RANGE");
        Check(applied.GetProperty("total").GetInt32()==41 && applied.GetProperty("missions").GetInt32()==1 &&
            (await Get(guest,url+"&since=528&before=529")).GetProperty("total").GetInt32()==1 &&
            (await Get(guest,url+"&search=missing")).GetProperty("total").GetInt32()==0 &&
            (await Get(guest,url+"&server="+server+"&session="+noSlot)).GetProperty("total").GetInt32()==1,
            "GM action, result, mission and time filters");
        var reader=await Get(staff,staffGm+"&action=player-warn");
        Check(reader.GetProperty("audit").GetBoolean() && reader.GetProperty("events")[0].GetProperty("target").GetString()=="Medic",
            "authorized mission audit");
        await sql($$$"""
            INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
            VALUES ('{{{server}}}','{{{mission}}}',81,63,'admin','{{{id}}}','','{"detail":"admin-tools | workspace | view opened"}'),
                ('{{{server}}}','{{{mission}}}',82,64,'admin','{{{id}}}','','{"detail":"spectator-follow | user | view opened","adminVisible":false}');
            """);
        var controls=await Get(guest,url+"&action=gm-*");
        Check(controls.GetProperty("total").GetInt32()==46 && controls.GetProperty("actions").GetProperty("admin-tools").GetInt32()==1 &&
            controls.GetProperty("events").EnumerateArray().All(e=>e.GetProperty("action").GetString()!.StartsWith("gm-")) &&
            (await Get(guest,url+"&outcome=viewed")).GetProperty("total").GetInt32()==1 &&
            (await Get(guest,url)).GetProperty("total").GetInt32()==48 &&
            (await guest.GetAsync(url+"&action=player-*")).StatusCode==HttpStatusCode.BadRequest,
            "editor filter retains mode requests, separates log views and excludes routine actions");
        var post=await GameRecords.GmEvents(db,id,null,null,server,mission,"gm-spawn",null,null,null,true,guild,default);
        Check(post?.Events.Single().Discord=="https://discord.com/channels/"+guild+"/222222222222222222/333333333333333333",
            "exact Discord post, independent of player display name");
        Check((await other.GetAsync(ownGm)).StatusCode==HttpStatusCode.Forbidden &&
            (await guest.GetAsync(ownGm)).StatusCode==HttpStatusCode.Unauthorized,"GM account ownership");
        foreach(var invalid in new[]{"&since=10&before=2","&server="+server,"&server="+server+"&session="+mission+"&since=1",
            "&cursor=invalid","&outcome=typo","&action=Bad%20Action","&search="+new string('x',121)})
            Check((await guest.GetAsync(url+invalid)).StatusCode==HttpStatusCode.BadRequest,"invalid GM filter "+invalid);
        await sql($"""
            DELETE FROM gc.admin_action_posts WHERE source_key='game/{server}/{mission}/35';
            DELETE FROM gc.admin_action_channel WHERE guild='{guild}';
            DELETE FROM gc.player_records WHERE identity='{id}' AND message='private-patient';
            """);
        Console.WriteLine("PASS GM history, mission clocks, role scopes, Discord links and stable pagination");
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
        await sql($"INSERT INTO gc.deleted_sessions(server_id,mission_id,deleted_by) VALUES ('{server}','{mission}','{Guid.NewGuid()}')");
        var cleared=await Get(guest,publicGame+"/leaderboard");
        Check((await Get(guest,url+"&server="+server+"&session="+mission)).GetProperty("total").GetInt32()==0 &&
            !(await Get(owner,profile+"&before=600")).GetProperty("sections").GetProperty("gmEvents").GetBoolean(),
            "deleted sessions disappear from GM summaries and tabs");
        var after=cleared.GetProperty("players").EnumerateArray().Single(r=>r.GetProperty("identity").GetString()==id);
        Check(after.GetProperty("sessions").GetInt32()==52 &&
            !after.GetProperty("bests").TryGetProperty("longestPlayerKillMetres",out _),"deletion invalidates warm standings");
        await sql($"DELETE FROM gc.deleted_sessions WHERE server_id='{server}'");
        Console.WriteLine("PASS public leaderboard, paired ratios, privacy, compressed ranges and deletion");
        await sql($"DELETE FROM gc.session_events WHERE server_id='{server}'; DELETE FROM gc.mission_players WHERE server_id='{server}'; DELETE FROM gc.mission_batches WHERE server_id='{server}'");
        await sql(ReportedFixtures.Clear(server));
        Console.WriteLine("PASS private player profile, service versions, records, mission history and patient redaction");
    }
}
