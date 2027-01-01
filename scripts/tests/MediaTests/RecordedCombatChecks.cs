using System.Net.Http.Json;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

internal static class RecordedCombatChecks
{
    internal static async Task Run(HttpClient owner,HttpClient staff,NpgsqlDataSource db,NpgsqlDataSource worker,
        Func<string,Task> sql,Func<Task<JsonElement>> diagnose)
    {
        var server=Guid.NewGuid();
        var mission=Guid.NewGuid();
        const string id="66666666-6666-6666-6666-666666666666";
        const string profile="/api/account/game/player?identity="+id;
        string helper=Guid.NewGuid().ToString(),victim=Guid.NewGuid().ToString(),native=Guid.NewGuid().ToString();
        var archive=Path.GetFullPath(Path.Combine(".local","platform-fixture",server.ToString("N")));
        static void Check(bool ok,string reason)
        {
            if (!ok) throw new Exception("Recorded combat: "+reason);
        }
        // Independent clocks put GAME at [30,150) on the session log. A missing
        // first batch makes first kills and streaks unsafe until the repair.
        await sql($$$"""
            INSERT INTO gc.mission_batches(server_id,mission_id,stream,revision,header,world,started_at,finished,source_complete,dropped_records)
            VALUES ('{{{server}}}','{{{mission}}}','history',2,
                    '{"connectedPlayers":2,"missionName":"Harbour","status":"completed","phases":[{"sessionSeconds":0,"phase":"BRIEFING"},{"sessionSeconds":20,"phase":"GAME"},{"sessionSeconds":140,"phase":"POSTGAME"}]}',
                    'Everon',1010,false,true,0),
                   ('{{{server}}}','{{{mission}}}','session',1,'{}','Everon',1000,false,false,0);
            """);
        await sql(ReportedFixtures.Posted(server));
        int seq=1;
        async Task Event(double seconds,string type,string actor,string target,string body,int relation=8,
            double range=0,int hit=0,double damage=10,int damageType=3,string? life=null)
        {
            var detail=JsonSerializer.Serialize(new {
                actorKind=actor.StartsWith("ai:")?"ai":"player",targetKind=target.StartsWith("ai:")?"ai":"player",
                actorEntity=life??actor+"-body",targetEntity=body,relation,distanceMetres=range,
                damageType,reportedDamage=damage,damageEventSequence=hit,weapon="Launcher.et",
                creditSource=type=="kill"?"lastDamage":"engine",hitRegion="head"
            });
            await using var q=worker.CreateCommand("""
                INSERT INTO gc.session_events(server_id,mission_id,sequence,session_seconds,event_type,actor,target,detail)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                """);
            foreach (var value in new object[]{server,mission,++seq,seconds,type,actor,target,detail})
                q.Parameters.AddWithValue(value);
            await q.ExecuteNonQueryAsync();
        }
        await Event(12,"shot",id,"","");
        await Event(20,"damage",id,"ai:0","0",range:8000);
        await Event(21,"aiKill",id,"ai:0","0",hit:seq);
        await Event(30,"shot",id,"","");
        await Event(30,"damage",helper,victim,"A");
        await Event(31,"damage",helper,victim,"A");
        await Event(32,"damage",id,victim,"A",range:425.5,damageType:4);
        await Event(40,"kill",id,victim,"A",range:9999,hit:seq);
        await Event(41,"damage",id,"ai:1","1",range:7);
        await Event(42,"aiKill",id,"ai:1","1",hit:seq);
        await Event(43,"damage",id,"ai:2","2",32,4000);
        await Event(44,"aiKill",id,"ai:2","2",32,4000,seq);
        await Event(45,"damage",helper,id,id+"-body",32,damage:25);
        await Event(46,"damage",id,id,id+"-body",2,damage:3);
        await Event(47,"damage",id,victim,"B",range:9000,damageType:9);
        await Event(48,"damage",id,"ai:3","3",range:3500);
        await Event(49,"aiKill",id,"ai:3","3",hit:seq-1);
        await Event(50,"damage",helper,"ai:4","4");
        await Event(51,"damage",id,"ai:5","5",range:1400);
        await Event(52,"aiKill",helper,"ai:5","5",hit:seq);
        await Event(53,"damage",native,"ai:6","6",range:1300);
        await Event(54,"aiKill",native,"ai:6","6",hit:seq);
        await Event(54.5,"damage","ai:11",id,id+"-body",4,damage:14);
        await Event(55,"death","ai:11",id,id+"-body",4,hit:seq);
        await Event(56,"damage",id,"ai:7","7",range:60);
        await Event(57,"aiKill",id,"ai:7","7",hit:seq);
        await Event(111,"damage",id,"ai:4","4",range:35,life:"second");
        await Event(112,"aiKill",id,"ai:4","4",hit:seq,life:"second");
        await Event(120,"grenade",id,"","");
        await Event(150,"shot",id,"","");
        await Event(150,"damage",id,"ai:8","8",range:10000);
        await Event(151,"aiKill",id,"ai:8","8",hit:seq);

        var players=new[]{id,helper,victim,native}.Select(identity=>new
        {
            identity,name="Fixture "+identity[..4],playSeconds=120,walkMetres=0,driveMetres=0,pilotMetres=0,radioSecondsClientReported=0,
            shots=0,grenades=0,bandagesOthers=0,kills=1,aiKills=6,deathsByPlayers=0,deathsByAI=0,
            teamKills=0,deaths=0,commanderMissions=0,leaderMissions=0,roles=Array.Empty<object>(),
            assignments=new[]{new {
                faction="US",groupId="",groupName="",leader="",role="",slotId=-1,fromSeconds=0,untilSeconds=120,
                playSeconds=120,walkMetres=0,driveMetres=0,pilotMetres=0,radioSecondsClientReported=0,
                shots=0,grenades=0,bandagesOthers=0,kills=0,aiKills=0,deathsByPlayers=0,deathsByAI=0,
                teamKills=0,deaths=0,commanderMissions=0,leaderMissions=0,ammo=Array.Empty<object>(),
                service=identity==native?(object)new {version=3,longestAIKillMetres=22,enemyAIKills=2}:
                    identity==helper?new {version=1,enemyAIKills=7}:null
            }}
        }).ToArray();
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new {
            schemaVersion=3,missionId=mission,world="Everon",startedAt=1015,revision=1,final=true,complete=true,
            durationSeconds=140,playtimeBasis="connectedDuringGame",population=new[]{new {fromSeconds=0,players=players.Length}},
            players,deaths=Array.Empty<object>()
        },new JsonSerializerOptions{DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull});
        Check(await Intake.Receive(db,archive,server,"stats",mission,1,bytes,default,true)
            && await MissionProjection.ProjectNext(worker,archive,default),"intake");
        Check(await RecordedCombat.ProjectNext(worker,default),"projection not enqueued");
        var p=await owner.GetFromJsonAsync<JsonElement>(profile);
        Check(p.GetProperty("coverage").GetProperty("openLogs").GetInt32()==1 &&
            p.GetProperty("coverage").GetProperty("partialLogs").GetInt32()==1 &&
            !p.GetProperty("service").TryGetProperty("firstKill",out _) &&
            !p.GetProperty("bests").TryGetProperty("longestKillStreak",out _),"gapped stream overclaim");
        // A late event batch can arrive without closing the world. Production
        // emits final stats and POSTGAME while both other streams are still open.
        var late=JsonSerializer.SerializeToUtf8Bytes(new {
            kind="sessionEvents",schemaVersion=1,sessionId=mission,world="Everon",startedAt=1000,
            revision=0,closed=false,droppedRecords=0,
            events=new[]{new {sequence=1,sessionSeconds=1,type="shot",actor=id,actorName="Fixture",target="",targetName="",
                weapon="",projectile="",magazine="",detail="",reportedDamage=0,damageType=-1,distanceMetres=-1}}
        });
        Check(await Intake.Receive(db,archive,server,"session",mission,0,late,default,true) &&
            await MissionProjection.ProjectNext(worker,archive,default),"late session intake");
        Check(await RecordedCombat.ProjectNext(worker,default) && !await RecordedCombat.ProjectNext(worker,default),"queue drainage");
        p=await owner.GetFromJsonAsync<JsonElement>(profile);
        var service=p.GetProperty("service");
        void Value(string key,double expected)=>Check(service.GetProperty(key).GetDouble()==expected,key);
        Value("enemyPlayerKills",1);Value("enemyAIKills",4);Value("friendlyAIKills",1);
        Value("killAssists",0);Value("aiKillAssists",1);Value("longestKillStreak",3);
        Value("firstKill",1);Value("firstPlayerKill",1);Value("explosiveKills",1);
        Value("closeQuartersKills",1);Value("longRangeKills",1);Value("matchDeaths",1);
        Value("matchShots",1);Value("deathsToEnemyAI",1);
        Value("damageDealt",70);Value("damageReceived",42);Value("friendlyDamageDealt",10);Value("friendlyDamageReceived",25);
        var region=p.GetProperty("regions").GetProperty("head");
        Check(region.GetProperty("dealt").GetInt32()==6 && region.GetProperty("damageDealt").GetInt32()==60 &&
            region.GetProperty("received").GetInt32()==3 && region.GetProperty("damageReceived").GetInt32()==42 &&
            region.GetProperty("kills").GetInt32()==3 && region.GetProperty("deaths").GetInt32()==1,
            "only credited enemy kinetic impacts in GAME count toward the kill map");
        Check(p.GetProperty("regionMissions").GetInt32()==1 &&
            (await owner.GetFromJsonAsync<JsonElement>(profile+"&before=1015")).GetProperty("regionMissions").GetInt32()==0,
            "region coverage follows selected dates");
        var best=p.GetProperty("bests");
        Check(best.GetProperty("longestPlayerKillMetres").GetProperty("value").GetDouble()==425.5 &&
            best.GetProperty("longestPlayerKillMetres").GetProperty("fromLog").GetBoolean() &&
            best.GetProperty("longestAIKillMetres").GetProperty("value").GetDouble()==60 &&
            !best.TryGetProperty("longestPlayerShotMetres",out _) && !service.TryGetProperty("headshotKills",out _),
            "credited hit and life isolation");
        var weapon=p.GetProperty("weapons")[0];
        Check(weapon.GetProperty("players").GetInt32()==1 && weapon.GetProperty("ai").GetInt32()==3 &&
            p.GetProperty("recent")[0].GetProperty("longest").GetDouble()==425.5 &&
            !p.GetRawText().Contains(victim) && !p.GetRawText().Contains(helper),"weapon evidence or privacy");
        Check((await owner.GetFromJsonAsync<JsonElement>(profile+"&before=1015")).GetProperty("sessions").GetInt32()==0,
            "legacy data leaked between periods");
        p=await staff.GetFromJsonAsync<JsonElement>("/api/admin/game/player?identity="+helper);
        service=p.GetProperty("service");
        Value("enemyAIKills",7);Value("killAssists",1);Value("aiKillAssists",0);
        Check(!p.GetProperty("bests").TryGetProperty("longestAIKillMetres",out _),"different actor");
        p=await staff.GetFromJsonAsync<JsonElement>("/api/admin/game/player?identity="+native);
        service=p.GetProperty("service");
        Value("enemyAIKills",2);Value("damageDealt",0);
        Check(p.GetProperty("regions").GetProperty("head").GetProperty("kills").GetInt32()==1,"native map alongside v3 totals");
        var report=$"/api/session-data/game/sessions/{server}/{mission}";
        var summary=await staff.GetFromJsonAsync<JsonElement>(report+"?report=true");
        Check(summary.GetProperty("scoreboard").GetProperty("regions").GetProperty("head").GetProperty("kills").GetInt32()==4 &&
            summary.GetProperty("summary").GetProperty("activity").GetArrayLength()>0,"mission map and activity");
        var participants=summary.GetProperty("scoreboard").GetProperty("players").EnumerateArray();
        Check(participants.Sum(row=>row.GetProperty("regions").TryGetProperty("head",out var head)?
            head.GetProperty("kills").GetInt32():0)==4,"participant location breakdown matches the report");
        var index=await staff.GetFromJsonAsync<JsonElement>($"/api/session-data/missions/{server}/{mission}/hit-locations");
        var feed=await staff.GetFromJsonAsync<JsonElement>(report+"/player/activity?identity="+id);
        var actions=feed.GetProperty("events").EnumerateArray().ToArray();
        JsonElement Action(double seconds)=>actions.Single(a=>a.GetProperty("seconds").GetDouble()==seconds);
        string? Location(double seconds)=>Action(seconds).GetProperty("region").GetString();
        Check(Location(42)=="head" && Location(55)=="head" && Action(55).GetProperty("incoming").GetBoolean() &&
            Location(40)==null && Location(49)==null && Location(151)==null && Location(44)=="head",
            "individual hits, friendly credit, unlinked, non-kinetic or outside-match deaths");
        Check(index.GetProperty(Action(55).GetProperty("sequence").ToString()).GetString()=="head" &&
            !index.TryGetProperty(Action(49).GetProperty("sequence").ToString(),out _),"playback event evidence");
        var hits=await owner.GetFromJsonAsync<JsonElement>("/api/account/game/player/activity?identity="+id+"&kind=dealt&search=ai%3A2");
        Check(hits.GetProperty("events").GetArrayLength()==1 &&
            hits.GetProperty("events")[0].GetProperty("region").GetString()=="head","career hit locations");
        var received=await staff.GetFromJsonAsync<JsonElement>(report+"/player/activity?identity="+victim+"&kind=deaths");
        Check(received.GetProperty("events").GetArrayLength()==1 &&
            received.GetProperty("events")[0].GetProperty("region").ValueKind==JsonValueKind.Null,"no location guessed from the death");
        var exchange=await staff.GetFromJsonAsync<JsonElement>(report+"/player/activity?identity="+id+"&kind=all&opponent=ai%3A2");
        Check(exchange.GetProperty("events").GetArrayLength()==2 && exchange.GetProperty("events").EnumerateArray()
            .All(e=>e.GetProperty("other").GetString()=="ai:2" && e.GetProperty("region").GetString()=="head"),
            "all hits with one unit stay in the selected mission");
        var single=await staff.GetFromJsonAsync<JsonElement>(report+"/player?identity="+native);
        Check(single.GetProperty("log").GetProperty("regions").GetProperty("head").GetProperty("kills").GetInt32()==1,
            "mission player map");
        Check(p.GetProperty("coverage").GetProperty("recovered").GetInt32()==0 &&
            p.GetProperty("bests").GetProperty("longestAIKillMetres").GetProperty("value").GetInt32()==22,"native v3 precedence");
        var history=await owner.GetFromJsonAsync<JsonElement>("/api/account/game/player/sessions?identity="+id+"&sort=longestKillMetres");
        Check(history.GetProperty("sessions")[0].GetProperty("longestKillMetres").GetDouble()==425.5,"history distance");
        var directory=await staff.GetFromJsonAsync<JsonElement>("/api/admin/game/players?sort=longestKillMetres");
        Check(directory.GetProperty("players")[0].GetProperty("longestKillMetres").GetDouble()==425.5,"directory distance");
        var roster=await AdminStatistics.Players(db,1,server,mission,default);
        var shooter=roster.EnumerateArray().Single(x=>x.GetProperty("identity").GetString()==id);
        Check(shooter.GetProperty("longest").GetDouble()==425.5 &&
            shooter.GetProperty("longest_match")[0].GetGuid()==server && shooter.GetProperty("longest_match")[1].GetGuid()==mission &&
            roster.EnumerateArray().Single(x=>x.GetProperty("identity").GetString()==native).GetProperty("longest").GetDouble()==22,
            "administration distance");
        var diagnostic=(await diagnose()).GetProperty("combatRecords");
        Check(diagnostic.GetProperty("rangeAvailable").GetBoolean() && diagnostic.GetProperty("rangeVerified").GetBoolean()
            && diagnostic.GetProperty("fromLog").GetBoolean() && diagnostic.GetProperty("pendingMissions").GetInt64()==0
            && diagnostic.GetProperty("rowsWithRange").GetInt64()==1,"diagnostic range and source");
        // A later immutable archive repair must clear a stale log result.
        await sql($$$"""
            UPDATE gc.mission_players SET details=null,longest_kill_metres=1000,
                recorded_combat='{"totals":{"enemyAIKills":1,"longestAIKillMetres":1000}}'
            WHERE server_id='{{{server}}}' AND identity='{{{native}}}';
            """);
        await MissionDetails.Backfill(worker,archive,default);
        var repaired=await AdminStatistics.Players(db,1,server,mission,default);
        Check(repaired.EnumerateArray().Single(x=>x.GetProperty("identity").GetString()==native)
            .GetProperty("longest").GetDouble()==22,"repaired native range");
        await sql($"""
            DELETE FROM gc.session_events WHERE server_id='{server}';
            DELETE FROM gc.mission_players WHERE server_id='{server}';
            DELETE FROM gc.mission_batches WHERE server_id='{server}';
            """);
        await sql(ReportedFixtures.Clear(server));
        Console.WriteLine("PASS recorded combat, phase windows, late batches, impact credit, assist expiry, native precedence and sorted ranges");
    }
}
