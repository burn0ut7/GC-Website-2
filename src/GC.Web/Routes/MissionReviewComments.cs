using Npgsql;

namespace GC.Web;

internal static class MissionReviewComments
{
    internal sealed record Comment(Guid Id,string Name,string Body,DateTime At,bool CanRemove,bool CanModerate);
    internal sealed record Page(List<Comment> Items,bool More);

    internal static async Task<Page?> Read(NpgsqlDataSource db,Guid mission,Guid? user,bool moderator,int offset,CancellationToken ct,int limit=20)
    {
        await using var command=db.CreateCommand("""
            SELECT c.id,c.name,c.body,CASE WHEN c.anonymous THEN date_trunc('day',c.created_at,'UTC') ELSE c.created_at END,
                c.user_id=$2 FROM gc.catalog_missions m
            LEFT JOIN LATERAL (
                SELECT CASE WHEN r.anonymous THEN t.anonymous_id ELSE t.id END AS id,
                    CASE WHEN r.anonymous THEN 'Anonymous' ELSE coalesce(nullif(p.display_name,''),'GC member') END AS name,
                    t.body,t.created_at,t.user_id,r.anonymous
                FROM gc.mission_reviews r JOIN gc.mission_review_comments t USING(catalog_id,user_id)
                JOIN gc.users u ON u.id=t.user_id AND u.moderation_state='active'
                LEFT JOIN gc.account_preferences p ON p.user_id=t.user_id
                WHERE r.positive IS NOT NULL AND t.removed_at IS NULL AND (r.catalog_id=m.id OR r.scenario_guid=upper(nullif(m.scenario_guid,'')))
                ORDER BY t.created_at DESC,id LIMIT $4 OFFSET $3
            ) c ON true WHERE m.id=$1 AND m.listed
            ORDER BY c.created_at DESC,c.id
            """);
        command.Parameters.AddWithValue(mission);
        command.Parameters.AddWithValue(user??Guid.Empty);
        command.Parameters.AddWithValue(offset);
        command.Parameters.AddWithValue(limit+1);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var items=new List<Comment>();
        do
        {
            if (reader.IsDBNull(0)) break;
            if (items.Count==limit) return new(items,true);
            items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetDateTime(3),
                moderator || reader.GetBoolean(4),moderator && !reader.GetBoolean(4)));
        } while(await reader.ReadAsync(ct));
        return new(items,false);
    }

    internal static async Task<bool> Remove(NpgsqlDataSource db,Guid mission,Guid comment,Guid user,bool moderator,CancellationToken ct,
        bool wholeReview=false)
    {
        await using var command=db.CreateCommand("""
            WITH target AS (
                UPDATE gc.mission_reviews r SET revision=gen_random_uuid(),positive=CASE WHEN NOT $5 THEN r.positive END
                FROM gc.mission_review_comments c,gc.catalog_missions m
                WHERE (CASE WHEN r.anonymous THEN c.anonymous_id ELSE c.id END)=$2
                    AND c.removed_at IS NULL AND (c.user_id=$3 OR $4) AND (NOT $5 OR ($4 AND c.user_id<>$3))
                    AND r.catalog_id=c.catalog_id AND r.user_id=c.user_id AND r.positive IS NOT NULL
                    AND m.id=$1 AND m.listed AND (m.id=r.catalog_id OR r.scenario_guid=upper(nullif(m.scenario_guid,'')))
                RETURNING r.catalog_id,r.user_id
            )
            UPDATE gc.mission_review_comments c SET body=NULL,removed_at=now(),removed_by=$3
            FROM target t WHERE c.catalog_id=t.catalog_id AND c.user_id=t.user_id AND c.removed_at IS NULL
            """);
        command.Parameters.AddWithValue(mission);
        command.Parameters.AddWithValue(comment);
        command.Parameters.AddWithValue(user);
        command.Parameters.AddWithValue(moderator);
        command.Parameters.AddWithValue(wholeReview);
        return await command.ExecuteNonQueryAsync(ct)==1;
    }
}
