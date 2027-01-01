using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

// Retained session events predate assignment service v3. Project only the facts
// they actually establish. Never invent a launch point, fatal hit zone, down,
// vehicle credit, sprint distance or sight time from an older recording.
public static class RecordedCombat
{
    public static async Task<bool> ProjectNext(NpgsqlDataSource db,CancellationToken ct)
    {
        Guid server,mission;
        await using (var next=db.CreateCommand("""
            SELECT server_id,mission_id FROM gc.combat_backfill ORDER BY started_at DESC LIMIT 1
            """))
        await using (var row=await next.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return false;
            server=row.GetGuid(0);
            mission=row.GetGuid(1);
        }
        // Use the same lock order as ingest and session deletion. A late batch
        // enqueues a full replacement after this transaction, never a partial sum.
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        if (await SessionDeletion.LockAndCheck(connection,tx,server,mission,ct)) return false;
        NpgsqlCommand Query(string sql)
        {
            var command=new NpgsqlCommand(sql,connection,tx);
            command.Parameters.AddWithValue(server);
            command.Parameters.AddWithValue(mission);
            return command;
        }
        await using (var take=Query("DELETE FROM gc.combat_backfill WHERE server_id=$1 AND mission_id=$2"))
            if (await take.ExecuteNonQueryAsync(ct)==0) return false;

        var players=new Dictionary<string,Player>();
        await using (var roster=Query("""
            SELECT identity,coalesce(jsonb_path_exists(details,'$.assignments[*].service ? (@.version >= 3)'),false)
            FROM gc.mission_players WHERE server_id=$1 AND mission_id=$2 AND identity<>''
            """))
        await using (var rows=await roster.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) players.TryAdd(rows.GetString(0),new(rows.GetBoolean(1)));
        if (players.Count==0) { await tx.CommitAsync(ct); return true; }

        var windows=new List<(double Start,double End)>();
        bool complete=false,open=false;
        await using (var period=Query("""
            WITH events AS (
                SELECT min(started_at) AS base,count(*)=max(revision)::bigint+1 AND max(dropped_records)=0 AS intact,
                    bool_or(finished) AS closed
                FROM gc.mission_batches WHERE server_id=$1 AND mission_id=$2 AND stream='session'
            )
            SELECT h.started_at-events.base,h.header,h.source_complete AND events.intact,NOT events.closed
            FROM gc.mission_batches h CROSS JOIN events
            WHERE h.server_id=$1 AND h.mission_id=$2 AND h.stream='history'
            ORDER BY h.revision DESC LIMIT 1
            """))
        await using (var row=await period.ExecuteReaderAsync(ct))
        {
            if (await row.ReadAsync(ct))
            {
                using var header=JsonDocument.Parse(row.GetString(1));
                windows=GameWindows(header.RootElement,row.GetInt64(0));
                complete=row.GetBoolean(2);
                open=row.GetBoolean(3);
            }
        }
        if (windows.Count>0)
        {
            var game=new Match(players,complete);
            await using (var events=Query("""
                SELECT sequence,session_seconds,event_type,actor,target,convert_to(detail,'UTF8')
                FROM gc.session_events WHERE server_id=$1 AND mission_id=$2
                    AND event_type IN ('damage','kill','aiKill','teamKill','death')
                    AND session_seconds >= $3 AND session_seconds < $4
                ORDER BY sequence
                """))
            {
                events.Parameters.AddWithValue(windows[0].Start);
                events.Parameters.AddWithValue(windows[^1].End);
                await using var rows=await events.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,ct);
                // Reuse the UTF-8 payload buffer. Avoid a UTF-16 string and a
                // second conversion back to UTF-8 for every damage notification.
                var buffer=new byte[4096];
                int window=0;
                while (await rows.ReadAsync(ct))
                {
                    int seq=rows.GetInt32(0);
                    double time=rows.GetDouble(1);
                    while (window<windows.Count && time>=windows[window].End) { window++; game.ResetBodies(); }
                    if (window==windows.Count || time<windows[window].Start) continue;
                    string kind=rows.GetString(2),actor=rows.GetString(3),target=rows.GetString(4);
                    int length=checked((int)rows.GetBytes(5,0,null,0,0));
                    if (length>buffer.Length) buffer=new byte[length];
                    if (rows.GetBytes(5,0,buffer,0,length)!=length) throw new InvalidDataException("Short session event");
                    using var data=JsonDocument.Parse(buffer.AsMemory(0,length));
                    game.Accept(seq,time,kind,actor,target,data.RootElement);
                }
            }
            // Shots dominate event volume. Count them in the database without
            // reading projectile details or transferring a row for every round.
            if(players.Values.Any(p=>!p.Native))
            await using (var shots=Query("""
                SELECT actor,count(*) FROM gc.session_events
                JOIN unnest($3::float8[],$4::float8[]) w(lo,hi) ON session_seconds>=lo AND session_seconds<hi
                WHERE server_id=$1 AND mission_id=$2 AND event_type='shot' AND actor<>'' GROUP BY actor
                """))
            {
                shots.Parameters.AddWithValue(windows.Select(w=>w.Start).ToArray());
                shots.Parameters.AddWithValue(windows.Select(w=>w.End).ToArray());
                await using var rows=await shots.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct)) players.GetValueOrDefault(rows.GetString(0))?.Add("matchShots",rows.GetInt64(1));
            }
            // Playback and activity read the same impact evidence. A later death
            // links by event sequence, even if the recording starts in another batch.
            await using (var locations=Query("""
                UPDATE gc.mission_batches SET hit_locations=$3::jsonb
                WHERE server_id=$1 AND mission_id=$2 AND stream='stats'
                    AND revision=(SELECT max(revision) FROM gc.mission_batches
                        WHERE server_id=$1 AND mission_id=$2 AND stream='stats')
                    AND hit_locations IS DISTINCT FROM $3::jsonb
                """))
            {
                locations.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,
                    game.Locations.Count==0 ? DBNull.Value : JsonSerializer.Serialize(game.Locations));
                await locations.ExecuteNonQueryAsync(ct);
            }
            await using var batch=new NpgsqlBatch(connection,tx);
            foreach (var (identity,player) in players)
            {
                // Native v3 owns its totals and range. Only anatomy comes from the log.
                var command=new NpgsqlBatchCommand(player.Native ? """
                    UPDATE gc.mission_players SET hit_regions=$4::jsonb
                    WHERE server_id=$1 AND mission_id=$2 AND identity=$3 AND hit_regions IS DISTINCT FROM $4::jsonb
                    """ : """
                    UPDATE gc.mission_players SET hit_regions=$4::jsonb,recorded_combat=$5::jsonb,longest_kill_metres=$6
                    WHERE server_id=$1 AND mission_id=$2 AND identity=$3
                      AND (hit_regions,recorded_combat,longest_kill_metres) IS DISTINCT FROM ($4::jsonb,$5::jsonb,$6)
                    """);
                command.Parameters.AddWithValue(server);
                command.Parameters.AddWithValue(mission);
                command.Parameters.AddWithValue(identity);
                command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)player.Regions.Snapshot()??DBNull.Value);
                if(!player.Native)
                {
                    command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text,(object?)player.Snapshot(game.Complete,open)??DBNull.Value);
                    command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Double,(object?)player.Longest??DBNull.Value);
                }
                batch.BatchCommands.Add(command);
                if (batch.BatchCommands.Count>=128)
                {
                    await batch.ExecuteNonQueryAsync(ct);
                    batch.BatchCommands.Clear();
                }
            }
            if (batch.BatchCommands.Count>0) await batch.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }

    private static string? Text(JsonElement obj,string key)=>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String
            && v.GetString() is {Length:>0 and <=1024} text ? text : null;
    private static double? Number(JsonElement obj,string key)=>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.Number
            && v.TryGetDouble(out var n) && n is >=0 and <=1e20 ? n : null;

    private static List<(double,double)> GameWindows(JsonElement header,long offset)
    {
        var result=new List<(double,double)>();
        if (header.ValueKind!=JsonValueKind.Object || !header.TryGetProperty("phases",out var phases)
            || phases.ValueKind!=JsonValueKind.Array) return result;
        double previous=-1;
        bool playing=false;
        foreach (var phase in phases.EnumerateArray())
        {
            if (Number(phase,"sessionSeconds") is not double current || current<previous || Text(phase,"phase") is not {} name)
                return [];
            if (playing && current>previous) result.Add((offset+previous,offset+current));
            previous=current;
            playing=name=="GAME";
        }
        if (playing && Number(header,"observedSeconds") is double end && end>previous)
            result.Add((offset+previous,offset+end));
        return result;
    }

    private sealed class Player(bool native)
    {
        public bool Native { get; }=native;
        public HitRegions Regions { get; }=new();
        private readonly Dictionary<string,double> totals=[];
        private readonly Dictionary<string,(int Players,int Ai)> weapons=new(StringComparer.OrdinalIgnoreCase);
        private bool capped;
        public double? Longest { get; private set; }
        internal void Add(string key,double count=1)
        {
            if(!Native)totals[key]=totals.GetValueOrDefault(key)+count;
        }
        internal void Best(string key,double value)
        {
            if (value>totals.GetValueOrDefault(key)) totals[key]=value;
        }
        internal void Range(bool ai,double metres)
        {
            Best(ai?"longestAIKillMetres":"longestPlayerKillMetres",metres);
            if (metres>(Longest??0)) Longest=metres;
            if (metres<10) Add("closeQuartersKills");
            else if (metres>300) Add("longRangeKills");
        }
        internal void Weapon(string name,bool ai)
        {
            if (!weapons.TryGetValue(name,out var counts) && weapons.Count>=32) { capped=true; return; }
            weapons[name]=ai?(counts.Players,counts.Ai+1):(counts.Players+1,counts.Ai);
        }
        internal string? Snapshot(bool complete,bool open)
        {
            if (totals.Count==0) return null;
            if (!complete)
            {
                // A missing death or a missing earlier kill changes these answers.
                totals.Remove("firstKill");
                totals.Remove("firstPlayerKill");
                totals.Remove("longestKillStreak");
            }
            return JsonSerializer.Serialize(new {totals,partial=!complete,open,weaponKillsIncomplete=capped,
                weaponKills=weapons.Select(w=>new {weapon=w.Key,players=w.Value.Players,ai=w.Value.Ai})});
        }
    }

    private sealed record Hit(int Sequence,string Actor,string Target,string Kind,string? Life,
        double? Distance,double Type,string? Weapon,string? Region);
    private sealed class Body
    {
        public Hit? Last;
        public readonly Dictionary<Player,double> Contributors=[];
        public int Streak;
        public bool Dead;
    }

    private sealed class Match(Dictionary<string,Player> players,bool complete)
    {
        // SCR_ECharacterDeathStatusRelations values in the recorded session contract.
        private const int EnemyAI=4,EnemyPlayer=8,FriendlyAI=16,FriendlyPlayer=32;
        private readonly Dictionary<string,Body> bodies=[];
        internal Dictionary<int,string> Locations { get; }=new();
        private bool first,firstPlayer;
        public bool Complete { get; private set; }=complete;
        public void ResetBodies()=>bodies.Clear();
        private Body? Find(string? id)
        {
            if (id is null) return null;
            if (bodies.TryGetValue(id,out var body)) return body;
            if (bodies.Count>=16384) { Complete=false;return null; }
            return bodies[id]=new();
        }

        public void Accept(int seq,double time,string kind,string actor,string target,JsonElement data)
        {
            var actorKind=Text(data,"actorKind");
            var victimKind=Text(data,"targetKind");
            if (victimKind is not ("player" or "ai") || target.Length==0) return;
            var source=actorKind=="player"?players.GetValueOrDefault(actor):null;
            var victim=victimKind=="player"?players.GetValueOrDefault(target):null;
            var life=Text(data,"actorEntity");
            var id=Text(data,"targetEntity");
            var body=Find(id);
            if (body is {Dead:true}) return;
            var self=actor==target || (life!=null && life==id);
            var relation=Number(data,"relation");
            var friendly=!self && relation is FriendlyAI or FriendlyPlayer;
            var enemy=!self && actorKind=="player" && actor.Length!=0 && relation==EnemyPlayer;
            var enemyAi=!self && actorKind=="ai" && actor.Length!=0 && relation==EnemyAI;
            if (kind=="damage")
            {
                // Exclude true damage, regeneration, bleeding and healing.
                if (Number(data,"reportedDamage") is not double damage || damage<=0 ||
                    Number(data,"damageType") is not double type || type is 0 or 8 or 9 or 10) return;
                var region=type==3?Text(data,"hitRegion"):null;
                if(!HitRegions.Known(region))region=null;
                if(region!=null)
                {
                    Locations[seq]=region;
                    if(source!=null && !self)
                    {
                        var dealt=source.Regions.For(region);
                        dealt.Dealt++;dealt.DamageDealt+=damage;
                    }
                    if(victim!=null)
                    {
                        var received=victim.Regions.For(region);
                        received.Received++;received.DamageReceived+=damage;
                    }
                }
                victim?.Add("damageReceived",damage);
                if (friendly) victim?.Add("friendlyDamageReceived",damage);
                if (source!=null && !self)
                {
                    source.Add("damageDealt",damage);
                    if (friendly) source.Add("friendlyDamageDealt",damage);
                }
                if (body==null) return;
                body.Last=null;
                if(enemyAi || enemy || friendly)
                    body.Last=new(seq,actor,target,victimKind,life,Number(data,"distanceMetres"),type,Text(data,"weapon"),region);
                if (!enemy || source==null || source.Native) return;
                if (body.Contributors.Count==8 && !body.Contributors.ContainsKey(source))
                {
                    var oldest=body.Contributors.MinBy(p=>p.Value);
                    if (time-oldest.Value<=60) Complete=false;
                    body.Contributors.Remove(oldest.Key);
                }
                body.Contributors[source]=time;
                return;
            }

            if (body!=null) body.Dead=true;
            victim?.Add("matchDeaths");
            if (victim!=null && !self)
            {
                switch (actorKind,relation)
                {
                    case ("player",EnemyPlayer): victim.Add("deathsToEnemyPlayers"); break;
                    case ("player",FriendlyPlayer): victim.Add("deathsToFriendlyPlayers"); break;
                    case ("ai",EnemyAI): victim.Add("deathsToEnemyAI"); break;
                    case ("ai",FriendlyAI): victim.Add("deathsToFriendlyAI"); break;
                }
            }
            if (friendly && source!=null && kind is "teamKill" or "aiKill")
                source.Add(victimKind=="ai"?"friendlyAIKills":"friendlyPlayerKills");
            bool ai=victimKind=="ai";
            // A location belongs to the impact explicitly credited by this death.
            // Delayed credit does not establish a fatal wound or a confirmed headshot.
            var hit=body?.Last;
            if (hit==null || hit.Sequence!=Number(data,"damageEventSequence") || hit.Actor!=actor ||
                hit.Target!=target || hit.Kind!=victimKind || (life!=null && hit.Life!=null && life!=hit.Life)) hit=null;
            if(hit?.Region is {} credited)Locations[seq]=credited;
            if(hit?.Region is {} location && ((enemy && kind==(ai?"aiKill":"kill")) || (enemyAi && !ai && kind=="death")))
            {
                if(source!=null)source.Regions.For(location).Kills++;
                if(victim!=null)victim.Regions.For(location).Deaths++;
            }
            if (!enemy || kind!=(ai?"aiKill":"kill")) return;
            bool opening=!first,openingPlayer=!ai && !firstPlayer;
            first=true;
            firstPlayer|=!ai;
            if (body!=null)
                foreach (var (helper,at) in body.Contributors)
                    if (helper!=source && time-at<=60) helper.Add(ai?"aiKillAssists":"killAssists");
            if (source==null || source.Native) return;
            source.Add(ai?"enemyAIKills":"enemyPlayerKills");
            if (opening) source.Add("firstKill");
            if (openingPlayer) source.Add("firstPlayerKill");
            if (Find(life) is {Dead:false} attacker)
                source.Best("longestKillStreak",++attacker.Streak);

            // Never substitute separation at death for range at impact. Require
            // the credited hit, same victim body and credited player, even on bleed-out.
            if (hit==null) return;
            if (hit.Distance is double range) source.Range(ai,range);
            if (hit.Type is 4 or 5 or 11) source.Add("explosiveKills");
            else if (hit.Type==2) source.Add("meleeKills");
            if ((hit.Weapon??Text(data,"weapon")) is {} weapon) source.Weapon(weapon,ai);
        }
    }
}
