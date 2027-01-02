using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal static class AdminModeration
{
    internal sealed record Change(string Action,string Revision,int Files,string? Reason=null);
    internal sealed record Page(List<JsonElement> Rows,int? Next);

    private const string Accounts = """
        WITH members AS (
            SELECT u.id,u.created_at,u.moderation_state status,u.xmin::text AS revision,
                coalesce(a.display_name,d.display_name,gc.member_name(u.id)) AS name,a.name_moderated AS reset,
                d.subject AS discord,d.display_name AS username,s.subject AS steam,g.identity AS player,c.id AS creator
            FROM gc.users u
            LEFT JOIN gc.account_preferences a ON a.user_id=u.id
            LEFT JOIN gc.external_identities d ON d.user_id=u.id AND d.provider='discord'
            LEFT JOIN gc.external_identities s ON s.user_id=u.id AND s.provider='steam'
            LEFT JOIN gc.verified_game_identities g ON g.steam_id=s.subject
            LEFT JOIN gc.media_creators c ON c.discord_id=d.subject AND c.guild_id=$5
            WHERE ($2='' OR u.moderation_state=$2) AND ($4::uuid IS NULL OR u.id=$4)
                AND ($1='' OR strpos(lower(concat_ws(' ',a.display_name,d.display_name,a.discord_nickname,
                    a.discord_account_name,d.subject,s.subject,u.id,g.identity)),lower($1))>0)
            ORDER BY u.created_at DESC,u.id LIMIT 41 OFFSET $3
        )
        SELECT (to_jsonb(m) || jsonb_build_object('lastAction',log.action,'lastAt',log.occurred_at))::text
        FROM members m LEFT JOIN LATERAL (
            SELECT action,occurred_at FROM gc.account_moderation_log WHERE target=m.id ORDER BY occurred_at DESC,id DESC LIMIT 1
        ) log ON true ORDER BY m.created_at DESC,m.id
        """;

    private const string Media = """
        WITH posts AS (
            SELECT p.id,p.published_at,p.provider,p.kind,p.caption,p.creator_id AS creator,p.xmin::text revision,
                coalesce(nullif(p.caption,''),nullif(p.title,''),'Removed post') AS title,
                coalesce(a.display_name,c.display_name,'Global Conflicts') AS name,d.user_id AS account,
                CASE WHEN p.removed_at IS NOT NULL THEN 'removed' WHEN p.hidden_at IS NOT NULL THEN 'hidden'
                    WHEN g.id IS NULL THEN 'unavailable' ELSE 'visible' END AS status,
                m.id AS mission,m.name AS mission_name,p.message_id
            FROM gc.media_posts p
            LEFT JOIN gc.media_creators c ON c.id=p.creator_id
            LEFT JOIN gc.external_identities d ON d.subject=c.discord_id AND d.provider='discord'
            LEFT JOIN gc.account_preferences a ON a.user_id=d.user_id
            LEFT JOIN gc.catalog_missions m ON m.id=p.mission_id AND m.listed
            LEFT JOIN gc.media_gallery g ON g.id=p.id
            WHERE (c.guild_id=$5 OR p.provider='site') AND ($4::uuid IS NULL OR p.id=$4 OR d.user_id=$4 OR m.id=$4)
                AND ($1='' OR strpos(lower(concat_ws(' ',a.display_name,c.display_name,p.title,p.caption,
                    m.name,p.provider,p.kind,p.id)),lower($1))>0)
        )
        SELECT ((to_jsonb(t)-'message_id') || jsonb_build_object('files',CASE WHEN message_id IS NULL THEN 1 ELSE
            (SELECT count(*) FROM gc.media_posts f WHERE f.message_id=t.message_id AND f.removed_at IS NULL) END))::text
        FROM posts t WHERE ($2='' OR status=$2)
        ORDER BY published_at DESC,id LIMIT 41 OFFSET $3
        """;

    private const string Activity = """
        WITH changes AS (
            SELECT 'accounts' category,l.occurred_at at,l.id::text key,l.actor actor_id,gc.audit_account_name(l.actor) actor,
                l.action,gc.audit_account_name(l.target) target,l.reason AS detail,l.target account,
                NULL::uuid media,NULL::text player,NULL::text server,NULL::text session,NULL::uuid mission
            FROM gc.account_moderation_log l
            UNION ALL
            SELECT 'media',l.occurred_at,l.id::text,l.actor,gc.audit_account_name(l.actor),l.action,
                coalesce(nullif(p.caption,''),nullif(p.title,''),c.display_name,'Media'),l.reason,d.user_id,
                p.id,NULL,NULL,NULL,p.mission_id
            FROM gc.media_actions l LEFT JOIN gc.media_posts p ON p.id=l.target
            LEFT JOIN gc.media_creators c ON c.id=coalesce(p.creator_id,l.target)
            LEFT JOIN gc.external_identities d ON d.subject=c.discord_id AND d.provider='discord'
            WHERE c.guild_id=$5 OR p.provider='site'
            UNION ALL
            SELECT 'players',r.created_at,r.id::text,r.author,r.author_name,r.kind,
                coalesce((SELECT name FROM gc.mission_players WHERE identity=r.identity ORDER BY revision DESC LIMIT 1),r.identity),
                r.message,d.user_id,NULL,r.identity,NULL,NULL,NULL
            FROM gc.player_records r LEFT JOIN gc.verified_game_identities g ON g.identity::text=lower(r.identity)
            LEFT JOIN gc.external_identities d ON d.subject=g.steam_id AND d.provider='steam'
            UNION ALL
            SELECT 'sessions',s.edited_at,s.server_id::text||s.mission_id::text,s.edited_by,gc.audit_account_name(s.edited_by),'Edited session',
                coalesce((SELECT header::jsonb->>'missionName' FROM gc.mission_batches WHERE server_id=s.server_id AND mission_id=s.mission_id
                    AND stream='history' ORDER BY revision DESC LIMIT 1),'Play record'),NULL,NULL,NULL,NULL,s.server_id::text,s.mission_id::text,NULL
            FROM gc.session_edits s
            UNION ALL
            SELECT 'sessions',s.deleted_at,s.server_id::text||s.mission_id::text,s.deleted_by,gc.audit_account_name(s.deleted_by),'Deleted session',
                s.mission_id::text,NULL,NULL,NULL,NULL,NULL,NULL,NULL FROM gc.deleted_sessions s
            UNION ALL
            SELECT 'missions',c.removed_at,c.id::text,
                CASE WHEN NOT r.anonymous OR c.user_id<>c.removed_by THEN c.removed_by END,
                CASE WHEN r.anonymous AND c.user_id=c.removed_by THEN 'Anonymous' ELSE gc.audit_account_name(c.removed_by) END,
                CASE WHEN r.positive IS NULL AND c.user_id<>c.removed_by THEN 'Removed review'
                     WHEN c.user_id=c.removed_by THEN 'Withdrew comment' ELSE 'Removed comment' END,
                m.name,NULL,CASE WHEN NOT r.anonymous THEN c.user_id END,NULL,NULL,NULL,NULL,c.catalog_id
            FROM gc.mission_review_comments c JOIN gc.catalog_missions m ON m.id=c.catalog_id
            JOIN gc.mission_reviews r ON r.catalog_id=c.catalog_id AND r.user_id=c.user_id
            WHERE c.removed_at IS NOT NULL
            UNION ALL
            SELECT 'missions',m.updated_at,m.id::text,m.edited_by,gc.audit_account_name(m.edited_by),'Last mission edit',
                m.name,NULL,NULL,NULL,NULL,NULL,NULL,CASE WHEN m.listed THEN m.id END FROM gc.catalog_missions m WHERE m.edited_by IS NOT NULL
            UNION ALL
            SELECT 'game',p.occurred_at,p.id::text,NULL,p.actor,p.action,p.target,p.outcome,NULL,NULL,NULL,
                CASE WHEN p.source_key LIKE 'game/%' THEN split_part(p.source_key,'/',2) END,
                CASE WHEN p.source_key LIKE 'game/%' THEN split_part(p.source_key,'/',3) END,NULL
            FROM gc.admin_action_posts p WHERE origin='Game' AND feed_visible
            UNION ALL
            SELECT 'launches',l.requested_at,l.request_id::text,NULL,coalesce(a.display_name,'Game'),
                'Mission launch',coalesce(m.name,'Unlisted mission'),l.status,a.user_id,NULL,NULL,NULL,NULL,m.id
            FROM gc.mission_launch_requests l LEFT JOIN gc.catalog_missions m ON m.id=l.catalog_id AND m.listed
            LEFT JOIN gc.account_preferences a ON l.requester_identity='website:'||a.user_id::text
        )
        SELECT (to_jsonb(c)-'key')::text FROM changes c
        WHERE ($2='' OR category=$2) AND ($4::uuid IS NULL OR account=$4 OR actor_id=$4 OR media=$4 OR mission=$4)
            AND ($1='' OR strpos(lower(concat_ws(' ',actor,action,target,detail,player,session)),lower($1))>0)
        ORDER BY at DESC,category,key DESC LIMIT 41 OFFSET $3
        """;

    // Filter before search and pagination so hidden values cannot be probed through matches.
    private const string MemberAccounts = """
        SELECT jsonb_build_object('id',u.id,'name',gc.member_name(u.id),'created_at',u.created_at)::text
        FROM gc.users u
        WHERE u.moderation_state='active' AND $2::text IN ('','active') AND ($4::uuid IS NULL OR u.id=$4)
          AND ($1='' OR strpos(lower(gc.member_name(u.id)),lower($1))>0)
        ORDER BY u.created_at DESC,u.id LIMIT 41 OFFSET $3
        """;

    private const string MemberActivity = """
        WITH changes AS (
            SELECT 'sessions' category,s.edited_at at,s.edited_by actor_id,'Edited session' action,
                'Session' target,s.server_id::text server,s.mission_id::text session,NULL::uuid mission
            FROM gc.session_edits s JOIN gc.reported_missions USING(server_id,mission_id)
            UNION ALL
            SELECT 'missions',m.updated_at,m.edited_by,'Last mission edit',m.name,NULL,NULL,m.id
            FROM gc.catalog_missions m WHERE m.listed AND m.edited_by IS NOT NULL
        )
        SELECT (to_jsonb(c)||jsonb_build_object('actor',gc.member_name(actor_id)))::text FROM changes c
        WHERE ($2='' OR category=$2) AND ($4::uuid IS NULL OR actor_id=$4 OR mission=$4)
          AND ($1='' OR strpos(lower(concat_ws(' ',gc.member_name(actor_id),action,target,session)),lower($1))>0)
        ORDER BY at DESC,category,server,session,mission LIMIT 41 OFFSET $3
        """;

    internal static async Task<Page> List(NpgsqlDataSource db,string guild,string section,
        string? search,string? filter,Guid? id,int offset,CancellationToken ct,bool staff=true)
    {
        var sql=section switch {
            "accounts"=>staff?Accounts:MemberAccounts,
            "media"=>Media,
            "activity"=>staff?Activity:MemberActivity,
            _=>throw new ArgumentException()
        };
        if(!staff && section=="media")filter="visible";
        await using var q=db.CreateCommand(sql);
        q.CommandTimeout=8;
        q.Parameters.AddWithValue(search?.Trim()??"");
        q.Parameters.AddWithValue(filter??"");
        q.Parameters.AddWithValue(offset);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)id??DBNull.Value);
        if(staff || section=="media")q.Parameters.AddWithValue(guild);
        var rows=new List<JsonElement>();
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            if(rows.Count==40)return new(rows,offset+40);
            rows.Add(JsonSerializer.Deserialize<JsonElement>(r.GetString(0)));
        }
        return new(rows,null);
    }

    internal static async Task<IResult> Moderate(Guid id,Change change,HttpContext http,IAntiforgery csrf,
        MediaStore store,NpgsqlDataSource db,CancellationToken ct)
    {
        if(!await csrf.IsRequestValidAsync(http) || change.Revision is not {Length:>0 and <=32} ||
            change.Files<1 || change.Action is not ("hide" or "restore" or "remove") ||
            change.Reason is {Length:>500} || change.Reason?.Contains('\0')==true || change.Revision.Contains('\0'))
            return Results.BadRequest();
        if(!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var actor))return Results.Unauthorized();
        if(change.Action=="remove")
        {
            // Preserve gallery ownership, live Discord permissions and deletion of grouped attachments.
            if(await MediaRoutes.Actor(http,store,await store.Space(ct),ct) is not {Moderate:true} moderator)
                return Results.Forbid();
            return await store.Remove(id,moderator,ct,change.Revision,change.Reason,change.Files)
                ? Results.NoContent() : Results.Conflict();
        }
        await using var q=db.CreateCommand("""
            WITH chosen AS (
                SELECT p.id,p.message_id FROM gc.media_posts p LEFT JOIN gc.media_creators c ON c.id=p.creator_id
                WHERE p.id=$1 AND (c.guild_id=$2 OR p.provider='site') AND p.removed_at IS NULL
                    AND p.xmin::text=$3 AND (p.hidden_at IS NULL)=$4
                    AND $5=(SELECT count(*) FROM gc.media_posts f WHERE (f.id=p.id OR f.message_id=p.message_id) AND f.removed_at IS NULL)
                FOR UPDATE OF p
            ), changed AS (
                UPDATE gc.media_posts p SET hidden_at=CASE WHEN $4 THEN now() END,announce_at=NULL
                FROM chosen WHERE (p.id=chosen.id OR p.message_id=chosen.message_id) AND p.removed_at IS NULL
                RETURNING p.id
            )
            INSERT INTO gc.media_actions(actor,target,action,reason)
            SELECT $6,$1,$7,nullif($8,'') WHERE EXISTS(SELECT FROM changed)
            """);
        q.Parameters.AddWithValue(id);q.Parameters.AddWithValue(store.Guild);q.Parameters.AddWithValue(change.Revision);
        q.Parameters.AddWithValue(change.Action=="hide");q.Parameters.AddWithValue(change.Files);
        q.Parameters.AddWithValue(actor);q.Parameters.AddWithValue(change.Action);q.Parameters.AddWithValue(change.Reason?.Trim()??"");
        return await q.ExecuteNonQueryAsync(ct)==1 ? Results.NoContent() : Results.Conflict();
    }
}
