using GC.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal sealed record MediaSpace(string Guild, string Role, string Uploads, string Alerts, string After);
internal sealed record MediaActor(Guid User, string Discord, Guid? Creator, string Name, bool Publish, bool Moderate);
internal sealed record MediaItem(Guid Id, Guid? CreatorId, string Creator, string Provider, string? Key,
    string Kind, string Title, DateTime? PublishedAt, Guid? MissionId, string? Mission, string? Channel, int Files, Guid? GroupId);
internal sealed record MediaPage(List<MediaItem> Items, int? Next);
internal sealed record MediaCreator(Guid Id, string Name, int Posts, string? YouTube, string? Twitch);
internal sealed record MediaChannel(Guid Id, Guid CreatorId, string Provider, string Key, string Label,
    DateTime LinkedAt, DateTime? CheckedAt, string? Failure, bool AlertsEnabled);

internal sealed partial class MediaStore(NpgsqlDataSource db, IConfiguration config, CatalogBrowseCache? catalog=null)
{
    internal string Guild => config["Discord:GuildId"] ?? "";
    readonly SemaphoreSlim refresh = new(1, 1);
    MissionCatalog.MediaMission[]? missions;
    DateTime validUntil;

    internal async Task<MediaSpace?> Space(CancellationToken ct)
    {
        await using var q = db.CreateCommand("""
            SELECT role_id,channel_id,alerts_id,after_message FROM gc.media_spaces WHERE guild_id=$1
                AND channel_id IS NOT NULL AND alerts_id IS NOT NULL
            """);
        q.Parameters.AddWithValue(Guild);
        await using var r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(Guild,r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3)) : null;
    }

    internal async Task<MediaPage> Browse(string? kind, string? search, Guid? creator, Guid? mission, Guid? post,
        int offset, int limit, CancellationToken ct)
    {
        await using var q = db.CreateCommand("""
            SELECT id,creator_id,creator,provider,remote_id,kind,coalesce(original.caption,p.title),published_at,
                CASE WHEN mission IS NOT NULL THEN mission_id END,mission,channel,
                CASE WHEN p.message_id IS NULL THEN 1 ELSE
                    (SELECT count(*)::int FROM gc.media_posts a WHERE a.message_id=p.message_id AND a.removed_at IS NULL) END,
                (SELECT a.id FROM gc.media_posts a WHERE a.message_id=p.message_id AND a.removed_at IS NULL ORDER BY a.id LIMIT 1)
            FROM gc.media_gallery p
            CROSS JOIN LATERAL (SELECT a.caption FROM gc.media_posts a WHERE a.id=p.id) original
            WHERE (guild_id=$1 OR provider='site') AND ($2='' OR kind=$2)
                AND ($3='' OR strpos(lower(concat_ws(' ',coalesce(original.caption,p.title),creator,mission,channel)),lower($3))>0)
                AND ($4::uuid IS NULL OR creator_id=$4)
                AND ($5::uuid IS NULL OR (mission_id=$5 AND mission IS NOT NULL))
                AND ($6::uuid IS NULL OR id=$6)
            ORDER BY (kind='live') DESC,published_at DESC,
                CASE WHEN provider='site' THEN CASE remote_id WHEN 'community' THEN 1 WHEN 'squad' THEN 2 ELSE 3 END END,
                p.id DESC LIMIT $7 OFFSET $8
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(kind ?? "");
        q.Parameters.AddWithValue(search?.Trim() ?? "");
        foreach (var filter in new[] {creator,mission,post})
            q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)filter ?? DBNull.Value);
        q.Parameters.AddWithValue(limit+1);
        q.Parameters.AddWithValue(offset);
        await using var r = await q.ExecuteReaderAsync(ct);
        List<MediaItem> items = [];
        while (await r.ReadAsync(ct))
        {
            if (items.Count == limit) return new(items,offset+limit);
            var provider = r.GetString(3);
            items.Add(new(r.GetGuid(0), r.IsDBNull(1)?null:r.GetGuid(1), r.GetString(2), provider,
                provider=="discord"?null:r.GetString(4), r.GetString(5), r.GetString(6),
                provider=="site"?null:r.GetDateTime(7), r.IsDBNull(8)?null:r.GetGuid(8),
                r.IsDBNull(9)?null:r.GetString(9), r.IsDBNull(10)?null:r.GetString(10), r.GetInt32(11),
                r.IsDBNull(12)?null:r.GetGuid(12)));
        }
        return new(items,null);
    }

    internal async Task<Guid?> Creator(string discord, string? name, CancellationToken ct)
    {
        await using var q = db.CreateCommand(name is null
            ? "SELECT id FROM gc.media_creators WHERE guild_id=$1 AND discord_id=$2"
            : """
              INSERT INTO gc.media_creators(guild_id,discord_id,display_name)
              SELECT $1,$2,$3 WHERE NOT EXISTS (
                  SELECT 1 FROM gc.external_identities d JOIN gc.users u ON u.id=d.user_id
                  WHERE d.provider='discord' AND d.subject=$2 AND u.moderation_state<>'active')
              ON CONFLICT(guild_id,discord_id) DO UPDATE SET display_name=excluded.display_name RETURNING id
              """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(discord);
        if (name is not null) q.Parameters.AddWithValue(name);
        return await q.ExecuteScalarAsync(ct) as Guid?;
    }

    internal async Task<List<MediaCreator>> Directory(Guid? creator,string? search,bool moderation,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH profiles AS (
                SELECT c.id,coalesce(a.display_name,c.display_name) AS name,
                    (SELECT count(*)::int FROM gc.media_gallery p WHERE p.creator_id=c.id) AS posts,
                    (SELECT channel_key FROM gc.media_channels ch WHERE ch.creator_id=c.id AND provider='youtube'
                        AND disconnected_at IS NULL AND failure IS DISTINCT FROM 'role') AS youtube,
                    (SELECT label FROM gc.media_channels ch WHERE ch.creator_id=c.id AND provider='twitch'
                        AND disconnected_at IS NULL AND failure IS DISTINCT FROM 'role') AS twitch
                FROM gc.media_creators c
                LEFT JOIN gc.external_identities d ON d.provider='discord' AND d.subject=c.discord_id
                LEFT JOIN gc.users u ON u.id=d.user_id
                LEFT JOIN gc.account_preferences a ON a.user_id=u.id
                WHERE c.guild_id=$1 AND ($2::uuid IS NULL OR c.id=$2) AND (u.id IS NULL OR u.moderation_state='active')
            )
            SELECT id,name,posts,youtube,twitch FROM profiles
            WHERE ($3 OR posts>0 OR youtube IS NOT NULL OR twitch IS NOT NULL)
                AND ($4='' OR strpos(lower(name),lower($4))>0)
            ORDER BY lower(name),id LIMIT 100
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)creator??DBNull.Value);
        q.Parameters.AddWithValue(moderation);
        q.Parameters.AddWithValue(search?.Trim()??"");
        var result=new List<MediaCreator>();
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct)) result.Add(new(r.GetGuid(0),r.GetString(1),r.GetInt32(2),
            r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4)));
        return result;
    }

    internal async Task<string?> DiscordId(Guid creator, CancellationToken ct)
    {
        await using var q = db.CreateCommand("SELECT discord_id FROM gc.media_creators WHERE guild_id=$1 AND id=$2");
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(creator);
        return await q.ExecuteScalarAsync(ct) as string;
    }

    internal async Task<MissionCatalog.MediaMission[]> Choices(string? search, CancellationToken ct)
    {
        await refresh.WaitAsync(ct);
        try
        {
            if (missions is null || DateTime.UtcNow >= validUntil)
            {
                // Reuse the website's resource-linked play history instead of
                // rescanning every session on a Discord autocomplete request.
                IReadOnlyList<MissionCatalog.MediaMission> list;
                if (catalog?.Current is {} cached) list=cached.Media;
                else
                {
                    List<MissionCatalog.MediaMission> fallback=[];
                    await MissionCatalog.Browse(db,[],ct,media:fallback);
                    list=fallback;
                }
                await using var q=db.CreateCommand("""
                    SELECT catalog_id,extract(epoch FROM max(requested_at))::bigint FROM gc.mission_launch_requests
                    WHERE status='completed' AND requested_at>now()-interval '2 days' GROUP BY catalog_id
                    """);
                var launches=new Dictionary<Guid,long>();
                await using var r=await q.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) launches[r.GetGuid(0)]=r.GetInt64(1);
                missions=list.Select(m=>launches.TryGetValue(m.Id,out var time) && time>(m.LastPlayed??0)
                        ? m with { LastPlayed=time } : m)
                    .OrderByDescending(m=>m.LastPlayed).ThenBy(m=>m.Name,StringComparer.OrdinalIgnoreCase)
                    .ThenBy(m=>m.Id).ToArray();
                validUntil = DateTime.UtcNow.AddSeconds(30);
            }
            var term = search?.Trim();
            var results = missions.AsEnumerable();
            if (!string.IsNullOrEmpty(term))
                results = results.Where(x=>x.Name.Contains(term,StringComparison.OrdinalIgnoreCase) ||
                    x.Map?.Contains(term,StringComparison.OrdinalIgnoreCase)==true)
                    .OrderByDescending(x=>x.Name.Equals(term,StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(x=>x.Name.StartsWith(term,StringComparison.OrdinalIgnoreCase));
            return results.Take(25).ToArray();
        }
        finally { refresh.Release(); }
    }

    internal async Task<Guid?> ResolveMission(string value,CancellationToken ct)
    {
        if (Guid.TryParse(value,out var id)) return id;
        var term=value.Trim();
        if (term.Length is 0 or >100) return null;
        var matches=(await Choices(term,ct)).Where(m=>m.Name.Equals(term,StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches is [var exact]?exact.Id:null;
    }

    // Message commands affect every attachment in that post. Signed-in edits and
    // Discord commands go through the same ownership and mission checks.
    internal async Task<int> Tag(Guid? item, string? message, Guid? mission, string discord, bool moderate, CancellationToken ct, Guid? actor=null)
    {
        await using var q = db.CreateCommand("""
            WITH chosen AS (
                SELECT id,message_id FROM gc.media_gallery
                WHERE guild_id=$1 AND (discord_id=$2 OR $3)
                    AND (id=$4::uuid OR message_id=$5::text) LIMIT 1
            ), changed AS (
                UPDATE gc.media_posts p SET mission_id=$6 FROM chosen
                WHERE (p.id=chosen.id OR p.message_id=chosen.message_id) AND p.removed_at IS NULL
                    AND ($6::uuid IS NULL OR EXISTS (SELECT 1 FROM gc.catalog_missions WHERE id=$6 AND listed))
                RETURNING p.id
            ), audit AS (
                INSERT INTO gc.media_actions(actor,target,action)
                SELECT $7,$4,CASE WHEN $6 IS NULL THEN 'unlink mission' ELSE 'link mission' END
                WHERE $7::uuid IS NOT NULL AND $4 IS NOT NULL AND EXISTS(SELECT FROM changed)
            )
            SELECT count(*)::int FROM changed
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(discord);
        q.Parameters.AddWithValue(moderate);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)item ?? DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)message ?? DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)mission ?? DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)actor ?? DBNull.Value);
        return (int)(await q.ExecuteScalarAsync(ct))!;
    }

    internal async Task<string?> MissionName(Guid mission,CancellationToken ct)
    {
        await using var q=db.CreateCommand("SELECT name FROM gc.catalog_missions WHERE id=$1 AND listed");
        q.Parameters.AddWithValue(mission);
        return await q.ExecuteScalarAsync(ct) as string;
    }

    internal async Task<string?> Latest(string discord, CancellationToken ct)
    {
        await using var q = db.CreateCommand("""
            SELECT message_id FROM gc.media_gallery
            WHERE guild_id=$1 AND discord_id=$2 AND provider='discord'
            ORDER BY published_at DESC, message_id DESC LIMIT 1
            """);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(discord);
        return await q.ExecuteScalarAsync(ct) as string;
    }

    internal async Task<bool> Caption(Guid id,string caption,MediaActor actor,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            WITH changed AS (
                UPDATE gc.media_posts p SET caption=$1 FROM gc.media_gallery g
                WHERE p.id=$2 AND g.id=p.id AND g.guild_id=$3 AND p.provider='discord'
                    AND p.removed_at IS NULL AND (g.discord_id=$4 OR $5) RETURNING p.id
            )
            INSERT INTO gc.media_actions(actor,target,action) SELECT $6,id,'caption' FROM changed
            """);
        q.Parameters.AddWithValue(MediaDiscord.Short(caption,240));
        q.Parameters.AddWithValue(id);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(actor.Discord);
        q.Parameters.AddWithValue(actor.Moderate);
        q.Parameters.AddWithValue(actor.User);
        return await q.ExecuteNonQueryAsync(ct)==1;
    }

    internal async Task<bool> Remove(Guid post, MediaActor actor, CancellationToken ct,
        string? revision=null, string? reason=null, int? expectedFiles=null)
    {
        await using var q = db.CreateCommand("""
            WITH chosen AS (
                SELECT source.id,source.message_id FROM gc.media_posts source
                LEFT JOIN gc.media_gallery g ON source.id=g.id
                LEFT JOIN gc.media_creators c ON c.id=source.creator_id
                WHERE source.id=$1 AND source.removed_at IS NULL AND (c.guild_id=$2 OR source.provider='site')
                    AND ((g.id IS NOT NULL AND ($3 OR g.discord_id=$4))
                      OR ($3 AND $6<>'' AND source.hidden_at IS NOT NULL))
                  AND ($6='' OR (source.xmin::text=$6 AND $8=(
                      SELECT count(*) FROM gc.media_posts p WHERE (p.id=source.id OR p.message_id=source.message_id) AND p.removed_at IS NULL)))
                FOR UPDATE OF source
            ), hidden AS (
                UPDATE gc.media_posts p SET removed_at=now(),announce_at=NULL,title='',caption=NULL
                FROM chosen WHERE (p.id=chosen.id OR p.message_id=chosen.message_id) AND p.removed_at IS NULL
                RETURNING p.message_id,p.alert_id
            ), cleanup AS (
                INSERT INTO gc.media_deletions(channel_id,message_id)
                SELECT CASE WHEN h.message_id IS NOT NULL THEN s.channel_id ELSE s.alerts_id END,
                    coalesce(h.message_id,h.alert_id)
                FROM hidden h JOIN gc.media_spaces s ON s.guild_id=$2
                WHERE h.message_id IS NOT NULL OR h.alert_id IS NOT NULL ON CONFLICT DO NOTHING
            )
            INSERT INTO gc.media_actions(actor,target,action,reason) SELECT $5,$1,'remove',nullif($7,'') WHERE EXISTS(SELECT FROM hidden)
            """);
        q.Parameters.AddWithValue(post);
        q.Parameters.AddWithValue(Guild);
        q.Parameters.AddWithValue(actor.Moderate);
        q.Parameters.AddWithValue(actor.Discord);
        q.Parameters.AddWithValue(actor.User);
        q.Parameters.AddWithValue(revision??"");
        q.Parameters.AddWithValue(reason?.Trim()??"");
        q.Parameters.AddWithValue(expectedFiles??0);
        return await q.ExecuteNonQueryAsync(ct)==1;
    }

    internal async Task Log(Guid actor, Guid target, string action, CancellationToken ct)
    {
        await using var q = db.CreateCommand("INSERT INTO gc.media_actions(actor,target,action) VALUES($1,$2,$3)");
        q.Parameters.AddWithValue(actor);
        q.Parameters.AddWithValue(target);
        q.Parameters.AddWithValue(action);
        await q.ExecuteNonQueryAsync(ct);
    }
}
