using System.Text.Json;

namespace GC.Infrastructure;

// One accumulator per requested player and time window. Only the private sets contain
// patient identities. Never return an assignment or a raw service object from this API.
internal sealed class PlayerService(bool scoreboard=false,bool ranking=false)
{
    internal HitRegions Regions { get; }=new();
    private double primarySeconds=-1;
    private string? primaryRole,primaryGroup,primaryFaction;
    internal sealed record Match(Guid Server,Guid Session,long StartedAt,string? Name);
    private sealed record Best(double Value,Match Match,string? Weapon,bool FromLog);
    private sealed class Weapon
    {
        public double? Players { get; set; }
        public double? Ai { get; set; }
        public double? Rounds { get; set; }
        public Dictionary<(string Projectile,string Magazine),double> Ammo { get; }=[];
    }
    private sealed class Role
    {
        public string? Name { get; set; }
        public double Seconds { get; set; }
        public double Selections { get; set; }
    }

    // Version is per assignment. Zero-fill sparse counts only once their version
    // has been observed. A missing range is never a measured zero-metre kill.
    private static readonly string[][] Counters=[
        ["aliveSeconds","unconsciousSeconds","incapacitations","recoveries",
         "enemyPlayerKills","enemyAIKills","friendlyAIKills","deathsToFriendlyPlayers",
         "fragThrows","smokeThrows","otherThrows","grenadeLauncherShots","rocketLauncherShots",
         "selfBandages","selfTourniquets","selfSaline","selfMorphine",
         "friendlyBandages","friendlyTourniquets","friendlySaline","friendlyMorphine","unconsciousTreatments",
         "driverSeconds","pilotSeconds","gunnerSeconds","passengerSeconds","passengerMetres","transportedPlayerMetres"],
        ["matchShots","matchDeaths","friendlyPlayerKills","deathsToEnemyPlayers","deathsToEnemyAI","deathsToFriendlyAI",
         "minesPlaced","chargesPlaced","vehiclesRepaired","vehiclesRefueled","casualtiesLoaded"],
        ["killAssists","aiKillAssists","headshotKills","explosiveKills","meleeKills","closeQuartersKills","longRangeKills",
         "vehicleKills","vehicleAssists","friendlyVehiclesDestroyed","enemyIncapacitations","enemyAIIncapacitations",
         "damageDealt","damageReceived","friendlyDamageDealt","friendlyDamageReceived","sprintMetres","adsSeconds"]
    ];
    private static readonly Dictionary<string,int> Introduced=Counters
        .SelectMany((group,i)=>group.Select(key=>(key,version:i+1)))
        // Optional on v3. Only an explicit count, including zero, is a measurement.
        .Append((key:"confirmedRevives",version:3)).ToDictionary(item=>item.key,item=>item.version);
    private readonly Dictionary<string,double> totals=[], service=[];
    private readonly Dictionary<string,Best> bests=[];
    private readonly Dictionary<string,Weapon> weapons=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,Role> roles=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,double> factions=[];
    private readonly HashSet<string> patients=new(StringComparer.OrdinalIgnoreCase);
    private readonly List<object> recent=[];
    private readonly List<object> assignments=[];
    private readonly int[] observed=new int[Counters.Length];
    private int sessions,partial,unversioned,recovered,partialLogs,openLogs,mixed,conscious,unconscious,dead;
    private bool patientsIncomplete, supportIncomplete, weaponKillsIncomplete, invalid;
    private const int MaxGroups=2048;
    private int ammoGroups;
    // K/D must use the same set of missions on both sides of each division.
    private int pairedMissions,deathlessMissions;
    private double pairedPlayers,pairedAI,pairedDeaths,pairedPlayerDeaths,pairedAIDeaths;
    private object Ratios()=>new {missions=pairedMissions,deathless=deathlessMissions,players=pairedPlayers,ai=pairedAI,deaths=pairedDeaths,
        playerDeaths=pairedPlayerDeaths,aiDeaths=pairedAIDeaths};

    private static JsonElement Field(JsonElement e,string name)=>
        e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var value) ? value : default;
    private static string? Text(JsonElement e,string name)=>
        Field(e,name) is {ValueKind:JsonValueKind.String} v && v.GetString() is {Length:>0 and <=1024} s ? s : null;
    private static double? Number(JsonElement value)=>
        value.ValueKind==JsonValueKind.Number && value.TryGetDouble(out var n) && n is >=0 and <=1e20 ? n : null;
    private static double? Count(JsonElement e,string key)=>Number(Field(e,key));
    private static bool Flag(JsonElement e,string name)=>Field(e,name).ValueKind==JsonValueKind.True;
    private static IEnumerable<JsonElement> Items(JsonElement e,string name)=>
        Field(e,name) is {ValueKind:JsonValueKind.Array} a ? a.EnumerateArray() : [];
    private static void Add(Dictionary<string,double> values,string key,double value)=>
        values[key]=values.GetValueOrDefault(key)+value;

    private static double Range(JsonElement s)=>
        Math.Max(Count(s,"longestPlayerKillMetres")??0,Count(s,"longestAIKillMetres")??0);

    internal static (bool Native,double? Metres) KillRange(JsonElement player)
    {
        bool native=false;
        double longest=0;
        foreach (var assignment in Items(player,"assignments"))
        {
            var record=Field(assignment,"service");
            if (Count(record,"version")!=3) continue;
            native=true;
            longest=Math.Max(longest,Range(record));
        }
        return (native,longest>0 ? longest : null);
    }

    private Weapon? Arm(string key)
    {
        if (weapons.TryGetValue(key,out var weapon)) return weapon;
        if (weapons.Count>=MaxGroups) { weaponKillsIncomplete=true; return null; }
        return weapons[key]=new();
    }

    private void Ammunition(JsonElement assignment)
    {
        foreach(var item in Items(assignment,"ammo"))
        {
            if (Count(item,"rounds") is not double rounds) continue;
            var weapon=Arm(Text(item,"weapon")??"");
            if (weapon is null) continue;
            weapon.Rounds=(weapon.Rounds??0)+rounds;
            if(scoreboard)continue;
            var key=(Text(item,"projectile")??"",Text(item,"magazine")??"");
            if (!weapon.Ammo.ContainsKey(key))
            {
                if (ammoGroups>=MaxGroups) { weaponKillsIncomplete=true; continue; }
                ammoGroups++;
            }
            weapon.Ammo[key]=weapon.Ammo.GetValueOrDefault(key)+rounds;
        }
    }

    private void Breakdown(JsonElement s,int version,Match match)
    {
        if (version<2) return;
        supportIncomplete|=Flag(s,"supportIncomplete");
        patientsIncomplete|=Flag(s,"patientsIncomplete");
        foreach(var item in Items(s,"patients"))
        {
            if (Text(item,"identity") is {} id && !string.IsNullOrWhiteSpace(id)) patients.Add(id);
            else patientsIncomplete=true;
        }
        if (version>=3) Combat(s,match,false);
    }

    private void Combat(JsonElement s,Match match,bool fromLog)
    {
        var values=fromLog?Field(s,"totals"):s;
        weaponKillsIncomplete|=Flag(s,"weaponKillsIncomplete");
        foreach (var item in Items(s,"weaponKills"))
        {
            if (Text(item,"weapon") is not {} name || Arm(name) is not {} weapon ||
                Count(item,"players") is not double players || Count(item,"ai") is not double ai)
            {
                weaponKillsIncomplete=true;
                continue;
            }
            weapon.Players=(weapon.Players??0)+players;
            weapon.Ai=(weapon.Ai??0)+ai;
        }
        BestOf("longestPlayerKillMetres");
        BestOf("longestAIKillMetres");
        BestOf("longestPlayerShotMetres","longestPlayerShotWeapon");
        BestOf("longestAIShotMetres","longestAIShotWeapon");
        BestOf("longestKillStreak");
        void BestOf(string key,string? weapon=null)
        {
            if (Count(values,key) is not double value || value<=0) return;
            if (!bests.TryGetValue(key,out var old) || value>old.Value)
                bests[key]=new(value,match,weapon==null?null:Text(s,weapon),fromLog);
        }
    }

    internal void Include(Match match,JsonElement counters,JsonElement details,JsonElement recorded,
        bool finished,bool complete,bool single)
    {
        sessions++;
        if (!finished || !complete) partial++;
        if (counters.ValueKind==JsonValueKind.Object)
            foreach (var field in counters.EnumerateObject())
                if (Number(field.Value) is double n) Add(totals,field.Name,n);
        if(!scoreboard)
        foreach (var r in Items(details,"roles"))
        {
            string key=Text(r,"prefab")??Text(r,"name")??"";
            if (!roles.TryGetValue(key,out var role))
            {
                if (roles.Count>=MaxGroups) { invalid=true; continue; }
                roles[key]=role=new();
            }
            role.Name??=Text(r,"name");
            role.Seconds+=Count(r,"seconds")??0;
            role.Selections+=Count(r,"selections")??0;
        }
        var previousPlayers=service.GetValueOrDefault("enemyPlayerKills");
        var previousAI=service.GetValueOrDefault("enemyAIKills");
        var previousDeaths=service.GetValueOrDefault("matchDeaths");
        var previousPlayerDeaths=service.GetValueOrDefault("deathsToEnemyPlayers");
        var previousAIDeaths=service.GetValueOrDefault("deathsToEnemyAI");
        int highest=0,lowest=int.MaxValue;
        bool first=false,firstPlayer=false;
        string? state=null;
        double last=-1,playerKills=0,aiKills=0,deaths=0,assists=0,treatments=0,longest=0;
        double? confirmedRevives=null;
        foreach (var a in Items(details,"assignments"))
        {
            var s=Field(a,"service");
            int version=Field(s,"version") is {ValueKind:JsonValueKind.Number} v && v.TryGetInt32(out var number)
                && number is >=1 and <=3 ? number : 0;
            highest=Math.Max(highest,version);
            lowest=Math.Min(lowest,version);
            var from=Count(a,"fromSeconds");
            var until=Count(a,"untilSeconds");
            var faction=Text(a,"faction");
            if(scoreboard && (Count(a,"playSeconds")??0)>primarySeconds)
            {
                primarySeconds=Count(a,"playSeconds")??0;
                primaryRole=Text(a,"role");primaryGroup=Text(a,"groupName");primaryFaction=faction;
            }
            if (!scoreboard && faction!=null && Count(a,"playSeconds") is double seconds && seconds>0)
            {
                if (factions.Count<MaxGroups || factions.ContainsKey(faction)) Add(factions,faction,seconds);
                else invalid=true;
            }
            if (single)
                assignments.Add(new {from,until,faction,group=Text(a,"groupName"),role=Text(a,"role"),
                    seconds=Count(a,"playSeconds"),version});
            Ammunition(a);
            if (version==0) continue;
            foreach (var field in s.EnumerateObject())
            {
                var key=field.Name;
                if (!Introduced.TryGetValue(key,out var min) || version<min) continue;
                if (Number(field.Value) is not double n) { invalid=true;continue; }
                Add(service,key,n);
                if (scoreboard || ranking || recent.Count>=12) continue;
                switch(key)
                {
                    case "enemyPlayerKills": playerKills+=n; break;
                    case "enemyAIKills": aiKills+=n; break;
                    case "matchDeaths": deaths+=n; break;
                    case "confirmedRevives": confirmedRevives=(confirmedRevives??0)+n; break;
                    case "killAssists" or "aiKillAssists": assists+=n; break;
                    case "friendlyBandages" or "friendlyTourniquets" or "friendlySaline" or "friendlyMorphine":
                        treatments+=n;
                        break;
                }
            }
            if (version>=3)
            {
                if (!scoreboard && !ranking && recent.Count<12)
                    longest=Math.Max(longest,Range(s));
                first|=Flag(s,"firstKill");
                firstPlayer|=Flag(s,"firstPlayerKill");
            }
            if (finished && complete && Text(s,"endState") is "conscious" or "unconscious" or "dead"
                && (until??0)>=last)
            {
                last=until??0;
                state=Text(s,"endState");
            }
            Breakdown(s,version,match);
        }
        if (highest==0) unversioned++;
        else if (lowest!=highest) mixed++;
        for (int i=0;i<highest;i++) observed[i]++;
        bool logged=highest<3 && Field(recorded,"totals").ValueKind==JsonValueKind.Object;
        bool fullLog=logged && !Flag(recorded,"partial");
        if (logged)
        {
            recovered++;
            if (!fullLog) partialLogs++;
            if (Flag(recorded,"open")) openLogs++;
            var values=Field(recorded,"totals");
            // Assignment counters always win, including a sparse, measured zero.
            foreach (var field in values.EnumerateObject())
            {
                if (Introduced.TryGetValue(field.Name,out var version) && version>highest &&
                    Number(field.Value) is double count) Add(service,field.Name,count);
            }
            if (fullLog)
            {
                foreach (var key in new[]{"enemyPlayerKills","enemyAIKills","matchDeaths","friendlyPlayerKills","friendlyAIKills",
                    "killAssists","aiKillAssists","damageDealt","damageReceived","friendlyDamageDealt","friendlyDamageReceived"})
                    service.TryAdd(key,0);
                first=Count(values,"firstKill")==1;
                firstPlayer=Count(values,"firstPlayerKill")==1;
            }
            Combat(recorded,match,true);
            if (!scoreboard && !ranking && recent.Count<12)
            {
                longest=Range(values);
                if (highest==0)
                {
                    playerKills=Count(values,"enemyPlayerKills")??0;
                    aiKills=Count(values,"enemyAIKills")??0;
                }
                if (highest<2) deaths=Count(values,"matchDeaths")??0;
                assists=(Count(values,"killAssists")??0)+(Count(values,"aiKillAssists")??0);
            }
        }
        // V2 introduced match deaths. A complete log can fill older assignments.
        // For mixed versions, never divide some assignments' deaths into all kills.
        if (!scoreboard && finished && complete &&
            (highest>=2 && lowest>=2 || fullLog && (highest==0 || highest==1 && lowest==1)))
        {
            pairedMissions++;
            pairedPlayers+=service.GetValueOrDefault("enemyPlayerKills")-previousPlayers;
            pairedAI+=service.GetValueOrDefault("enemyAIKills")-previousAI;
            var matchDeaths=service.GetValueOrDefault("matchDeaths")-previousDeaths;
            pairedDeaths+=matchDeaths;
            if (matchDeaths==0)deathlessMissions++;
            pairedPlayerDeaths+=service.GetValueOrDefault("deathsToEnemyPlayers")-previousPlayerDeaths;
            pairedAIDeaths+=service.GetValueOrDefault("deathsToEnemyAI")-previousAIDeaths;
        }
        if (first) Add(service,"firstKill",1);
        if (firstPlayer) Add(service,"firstPlayerKill",1);
        switch(state)
        {
            case "conscious": conscious++; break;
            case "unconscious": unconscious++; break;
            case "dead": dead++; break;
        }
        if (!scoreboard && !ranking && recent.Count<12)
            recent.Add(new {match,finished,complete,state,version=highest,seconds=Count(counters,"playSeconds"),
                players=highest>0||fullLog||playerKills>0?(double?)playerKills:null,
                ai=highest>0||fullLog||aiKills>0?(double?)aiKills:null,
                assists=highest>=3||fullLog||assists>0?(double?)assists:null,treatments=highest>0?(double?)treatments:null,
                longest=longest>0?(double?)longest:null,deaths=highest>=2||fullLog||deaths>0?(double?)deaths:null,kills=Count(counters,"kills"),aiKills=Count(counters,"aiKills"),
                confirmedRevives,sessionDeaths=Count(counters,"deaths")});
    }

    internal bool ObservedPatients=>observed[1]>0;

    private void Finish()
    {
        for (int i=0;i<Counters.Length && observed[i]>0;i++)
            foreach (var key in Counters[i]) service.TryAdd(key,0);
        if (observed[1]>0) service["patients"]=patients.Count;
        if (observed[2]>0 || recovered>partialLogs)
        {
            service.TryAdd("firstKill",0);
            service.TryAdd("firstPlayerKill",0);
            service["longestKillStreak"]=bests.GetValueOrDefault("longestKillStreak")?.Value??0;
        }
    }

    // Public, mission-local rows deliberately omit accounts, events, individual
    // assignments and ammunition details. Reuse the same measurement rules as My Stats.
    internal object Score(string identity,string name,HashSet<string> recipients)
    {
        Finish();
        recipients.UnionWith(patients);
        return new {
            identity,name,totals,service,regions=Regions.Values,role=primaryRole,group=primaryGroup,faction=primaryFaction,
            bests=bests.ToDictionary(p=>p.Key,p=>new {p.Value.Value,p.Value.Weapon}),
            endings=new {conscious,unconscious,dead},
            coverage=new {patientsIncomplete,supportIncomplete,weaponKillsIncomplete,partial=partial>0||partialLogs>0||invalid||mixed>0},
            weapons=weapons.Select(p=>new {weapon=p.Key,p.Value.Players,p.Value.Ai,p.Value.Rounds})
        };
    }

    // Only gameplay aggregates are ever serialized for the public board. In particular,
    // distinct patient IDs, match histories, Discord and account data are not part of a row.
    internal object Standing(string identity,string name)
    {
        Finish();
        return new {
            identity,name,sessions,totals,service,ratios=Ratios(),endings=new {conscious,unconscious,dead},
            bests=bests.ToDictionary(p=>p.Key,p=>new {p.Value.Value}),
            coverage=new {patientsIncomplete,supportIncomplete,weaponKillsIncomplete,
                partial=partial>0||partialLogs>0||mixed>0||invalid},
            regions=Regions.Values,
            roles=roles.Select(p=>new {prefab=p.Key,p.Value.Name,p.Value.Seconds,p.Value.Selections}),
            factions=factions.Select(p=>new {faction=p.Key,seconds=p.Value}),
            ammunition=weapons.Values.SelectMany(w=>w.Ammo).GroupBy(a=>a.Key)
                .Select(g=>new {projectile=g.Key.Projectile,magazine=g.Key.Magazine,rounds=g.Sum(a=>a.Value)}),
            weapons=weapons.Select(p=>new {weapon=p.Key,p.Value.Players,p.Value.Ai,p.Value.Rounds})
        };
    }

    internal object Result(string identity,string? name,string? accountName,object? log,GameRecords.ProfileSections? sections)
    {
        Finish();
        return new {
            identity,name,accountName,sessions,totals,service,bests,recent,assignments,log,ratios=Ratios(),sections,
            regions=Regions.Values,regionMissions=Regions.Missions,
            coverage=new {observed,partial,unversioned,recovered,partialLogs,openLogs,mixed,invalid,patientsIncomplete,supportIncomplete,weaponKillsIncomplete},
            endings=new {conscious,unconscious,dead},
            roles=roles.Select(p=>new {prefab=p.Key,p.Value.Name,p.Value.Seconds,p.Value.Selections}).OrderByDescending(r=>r.Seconds),
            factions=factions.Select(p=>new {faction=p.Key,seconds=p.Value}).OrderByDescending(f=>f.seconds),
            weapons=weapons.Select(p=>new {weapon=p.Key,p.Value.Players,p.Value.Ai,p.Value.Rounds,
                ammo=p.Value.Ammo.Select(a=>new {projectile=a.Key.Projectile,magazine=a.Key.Magazine,rounds=a.Value})
                    .OrderByDescending(a=>a.rounds)}).OrderByDescending(w=>(w.Players??0)+(w.Ai??0)).ThenByDescending(w=>w.Rounds)
        };
    }
}
