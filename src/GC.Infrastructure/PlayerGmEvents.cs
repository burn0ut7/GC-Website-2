using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static partial class GameRecords
{
    public sealed record ProfileSections(bool GmEvents,bool Records,Guid? MediaCreator);
    public sealed record GmEvent(Guid Server,Guid Session,string Mission,int Sequence,double Seconds,
        long OccurredAt,string Action,string Outcome,string? Target,string? Discord);
    public sealed record GmHistory(List<GmEvent> Events,int Total,int Missions,int Blocked,
        Dictionary<string,int> Actions,string? Next,bool Audit);

    // Attribute the action to the original game identity, never a name, target or
    // current Discord role. A GM can act without taking a slot in that mission.
    // One session clock per mission also prevents duplicate rows from later batches.
    private const string GmSource="""
        FROM gc.session_events e
        JOIN LATERAL (
            SELECT b.started_at,b.world FROM gc.mission_batches b
            WHERE b.server_id=e.server_id AND b.mission_id=e.mission_id AND b.stream='session'
            ORDER BY revision DESC LIMIT 1
        ) clock ON true
        CROSS JOIN LATERAL json_to_record(e.detail::json) log(detail text)
        CROSS JOIN LATERAL (
            SELECT split_part(log.detail,' | ',1) AS action,
                   split_part(log.detail,' | ',-1) AS result
        ) fields
        WHERE e.event_type='admin' AND e.actor<>'' AND e.actor<>'00000000-0000-0000-0000-000000000000'
          AND lower(e.actor)=lower($1) AND (e.actor=$1 OR $4)
          AND ($2::bigint IS NULL OR clock.started_at+e.session_seconds >= $2)
          AND ($3::bigint IS NULL OR clock.started_at+e.session_seconds < $3)
          AND ($5::uuid IS NULL OR (e.server_id=$5 AND e.mission_id=$6::uuid))
          AND NOT EXISTS(SELECT FROM gc.deleted_sessions d WHERE d.server_id=e.server_id AND d.mission_id=e.mission_id)
          AND fields.action ~ '^[a-z][a-z0-9-]{0,63}$'
          AND fields.action NOT IN ('auto-admin','linked-auto-admin','slot-self-select','jip')
          AND fields.action NOT LIKE 'chat-%'
          AND (fields.action LIKE 'gm-%' OR fields.action='game-master'
               OR gc.visible_admin_event(e.detail::jsonb))
        """;

    private static void GmParameters(NpgsqlCommand q,string identity,long? since,long? before,Guid? server,Guid? session)
    {
        Scope(q,identity,since,before);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)session??DBNull.Value);
    }

    // A player who only ran the editor may have no mission_players row at all.
    private static async Task<string> GmActorName(NpgsqlDataSource db,string identity,long? since,long? before,
        Guid? server,Guid? session,CancellationToken ct)
    {
        await using var query=db.CreateCommand($"""
            SELECT nullif(trim(e.detail::json->>'actorName'),'') {GmSource}
            ORDER BY clock.started_at+e.session_seconds DESC,e.sequence DESC LIMIT 1
            """);
        GmParameters(query,identity,since,before,server,session);
        var name=await query.ExecuteScalarAsync(ct) as string;
        return name is {Length:>0 and <=120} && !Guid.TryParse(name,out _) ? name : "Game Master";
    }

    public static async Task<ProfileSections> Sections(NpgsqlDataSource db,string identity,long? since,long? before,
        Guid? server,Guid? session,bool publicProfile,bool staff,string guild,CancellationToken ct)
    {
        // One short lookup, no audit rows, gallery payloads or message text.
        var personal=!publicProfile && session==null;
        var extra=personal ? """
            ,EXISTS(SELECT FROM gc.player_records r WHERE r.identity=$1 AND ($7 OR NOT r.admin_only)),
            (SELECT c.id FROM gc.verified_game_identities g
             JOIN gc.external_identities s ON s.provider='steam' AND s.subject=g.steam_id
             JOIN gc.external_identities d ON d.provider='discord' AND d.user_id=s.user_id
             JOIN gc.media_creators c ON c.guild_id=$8 AND c.discord_id=d.subject
             WHERE g.identity::text=lower($1) AND EXISTS(
                SELECT FROM gc.media_gallery m WHERE m.creator_id=c.id AND (m.guild_id=$8 OR m.provider='site'))
             LIMIT 1)
            """ : ",false,NULL::uuid";
        await using var query=db.CreateCommand($"SELECT EXISTS(SELECT 1 {GmSource}){extra}");
        GmParameters(query,identity,since,before,server,session);
        if(personal){query.Parameters.AddWithValue(staff);query.Parameters.AddWithValue(guild);}
        await using var reader=await query.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(reader.GetBoolean(0),reader.GetBoolean(1),reader.IsDBNull(2)?null:reader.GetGuid(2));
    }

    public static async Task<GmHistory?> GmEvents(NpgsqlDataSource db,string identity,long? since,long? before,
        Guid? server,Guid? session,string? action,string? outcome,string? search,string? cursor,
        bool audit,string guild,CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identity) || identity.Length>256 || identity.Contains('\0') ||
            server.HasValue!=session.HasValue || session.HasValue && (since.HasValue || before.HasValue) ||
            since is <0 or >253402300799 || before is <0 or >253402300799 || since>=before ||
            search?.Length>120 || search?.Contains('\0')==true ||
            action!=null && !Regex.IsMatch(action,@"\A[a-z][a-z0-9-]{0,63}\z") ||
            outcome is not (null or "applied" or "requested" or "blocked" or "failed" or "recorded"))return null;
        long at=long.MaxValue;
        Guid host=default,mission=default;
        int sequence=0;
        if(cursor!=null && (cursor.Length>100 || cursor.Split('.') is not [var time,var s,var m,var n] ||
            !long.TryParse(time,out at) || at<0 || !Guid.TryParseExact(s,"N",out host) ||
            !Guid.TryParseExact(m,"N",out mission) || !int.TryParse(n,out sequence) || sequence<1))return null;
        const int pageSize=40;
        // Keep counts over the complete filtered history. Resolve targets and Discord
        // references only for the requested page. Failed attempts are not achievements.
        await using var query=db.CreateCommand($"""
            WITH scoped AS MATERIALIZED (
                SELECT e.server_id,e.mission_id,e.sequence,clock.world,fields.action,
                    floor((clock.started_at+e.session_seconds)*1000)::bigint AS occurred,
                    CASE
                      WHEN lower(fields.result) ~ '^(rejected|blocked|denied|unauthorized|forbidden|admin login required|an active admin login is required)' THEN 'blocked'
                      WHEN lower(fields.result) ~ '^(fail|error|cancel|invalid|unable)' THEN 'failed'
                      WHEN lower(fields.result) ~ '^(pending|dispatched|requested|website-launch-accepted)' THEN 'requested'
                      WHEN gc.discord_game_action_applied(fields.action,split_part(log.detail,' | ',2),fields.result)
                        OR lower(fields.result) ~ '^(applied |accepted$)' THEN 'applied'
                      ELSE 'recorded' END AS outcome
                {GmSource}
            ), names AS MATERIALIZED (
                SELECT r.server_id,r.mission_id,coalesce(nullif(ed.fields->>'missionName',''),
                    nullif(h.header::json->>'missionName',''),r.world) AS name
                FROM (SELECT DISTINCT server_id,mission_id,world FROM scoped) r
                LEFT JOIN gc.session_edits ed USING(server_id,mission_id)
                LEFT JOIN LATERAL (
                    SELECT header FROM gc.mission_batches b WHERE b.server_id=r.server_id
                        AND b.mission_id=r.mission_id AND b.stream='history' ORDER BY revision DESC LIMIT 1
                ) h ON true
            ), candidates AS MATERIALIZED (
                SELECT s.*,n.name FROM scoped s JOIN names n USING(server_id,mission_id)
                WHERE ($7::text IS NULL OR s.outcome=$7)
                  AND ($8='' OR strpos(lower(n.name),lower($8))>0)
            ), filtered AS MATERIALIZED (
                SELECT * FROM candidates WHERE ($9::text IS NULL OR action=$9)
            ), page AS (
                SELECT * FROM filtered
                WHERE (occurred,server_id,mission_id,sequence)<($10,$11,$12,$13)
                ORDER BY occurred DESC,server_id DESC,mission_id DESC,sequence DESC LIMIT $14
            ), counts AS (
                SELECT count(*)::int AS total,count(DISTINCT (server_id,mission_id))::int AS missions,
                       count(*) FILTER(WHERE outcome='blocked')::int AS blocked,
                       (SELECT jsonb_object_agg(action,amount) FROM (
                           SELECT action,count(*) AS amount FROM candidates GROUP BY action
                       ) groups) AS actions
                FROM filtered
            )
            SELECT c.total,c.missions,c.blocked,c.actions,p.server_id,p.mission_id,p.name,p.sequence,
                   e.session_seconds,p.occurred,p.action,p.outcome,
                   gc.named_admin_event(e.server_id,e.mission_id,e.detail::jsonb)->>'targetName',
                   CASE WHEN p.action IN ('gm-spawn','gm-take-control','gear-spawn','vehicle-spawn','gm-heal','gm-move',
                       'gm-delete','gm-resupply','gm-teleport','gear-create-crate') THEN split_part(e.detail::json->>'detail',' | ',2) END,
                   channel.channel,post.message_id
            FROM counts c LEFT JOIN page p ON true
            LEFT JOIN gc.session_events e USING(server_id,mission_id,sequence)
            LEFT JOIN gc.admin_action_posts post ON $15 AND post.origin='Game'
                AND post.source_key='game/'||p.server_id||'/'||p.mission_id||'/'||p.sequence
            LEFT JOIN gc.admin_action_channel channel ON channel.guild=$16 AND post.message_id IS NOT NULL
            ORDER BY p.occurred DESC,p.server_id DESC,p.mission_id DESC,p.sequence DESC
            """);
        GmParameters(query,identity,since,before,server,session);
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)outcome??DBNull.Value);
        query.Parameters.AddWithValue(search?.Trim()??"");
        query.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)action??DBNull.Value);
        query.Parameters.AddWithValue(at);query.Parameters.AddWithValue(host);query.Parameters.AddWithValue(mission);
        query.Parameters.AddWithValue(sequence);query.Parameters.AddWithValue(pageSize+1);
        query.Parameters.AddWithValue(audit);query.Parameters.AddWithValue(guild);
        await using var rows=await query.ExecuteReaderAsync(ct);
        List<GmEvent> events=[];
        int total=0,missions=0,blocked=0;
        Dictionary<string,int> actions=[];
        string? next=null;
        while(await rows.ReadAsync(ct))
        {
            if(events.Count==0)
            {
                total=rows.GetInt32(0);missions=rows.GetInt32(1);blocked=rows.GetInt32(2);
                if(!rows.IsDBNull(3))actions=JsonSerializer.Deserialize<Dictionary<string,int>>(rows.GetString(3))??[];
                if(rows.IsDBNull(4))break;
            }
            if(events.Count==pageSize)
            {
                var last=events[^1];
                next=$"{last.OccurredAt}.{last.Server:N}.{last.Session:N}.{last.Sequence}";
                break;
            }
            string? Value(int i)=>rows.IsDBNull(i)?null:rows.GetString(i);
            string? discord=null;
            if(audit && Snowflake(guild) && Value(14) is {} channel && Snowflake(channel) && Value(15) is {} message && Snowflake(message))
                discord=$"https://discord.com/channels/{guild}/{channel}/{message}";
            var code=rows.GetString(10);
            events.Add(new(rows.GetGuid(4),rows.GetGuid(5),rows.GetString(6),rows.GetInt32(7),rows.GetDouble(8),
                rows.GetInt64(9),code,rows.GetString(11),GmTarget(code,Value(12),Value(13),audit),discord));
        }
        return new(events,total,missions,blocked,actions,next,audit);
    }

    private static bool Snowflake(string value)=>value.Length is >=15 and <=20 && value.All(char.IsAsciiDigit);

    // Return a display name or an item name. Never copy raw context, coordinates,
    // moderation reasons, internal IDs, chat text or arbitrary audit outcomes.
    private static string? GmTarget(string code,string? name,string? context,bool audit)
    {
        if(code is "gm-enter" or "game-master" or "admin-login" or "session-log" or "admin-tools")return null;
        if(!audit && code.StartsWith("player-",StringComparison.Ordinal))return null;
        if(!string.IsNullOrWhiteSpace(name) && name.Length<=120 && !Guid.TryParse(name,out _) &&
            !Regex.IsMatch(name,@"[=\r\n{}|]|[0-9]{15,}|(?:\d+\.){3}\d+|[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}"))return name.Trim();
        if(context==null || AdminPrefab(context) is not {Length:>0 and <=100} file)return null;
        return Regex.IsMatch(file,@"^[\p{L}\p{N} -]+$") ? file : null;
    }

    public static string? AdminPrefab(string context)
    {
        var prefab=Regex.Match(context,@"\bprefab=(?:\{[^}]+\})?([^\s\]]+)");
        if(!prefab.Success)return null;
        return Path.GetFileNameWithoutExtension(prefab.Groups[1].Value).Replace('_',' ');
    }
}
