using Npgsql;

namespace GC.Web;

internal static class MissionReviewComments
{
    internal sealed record Comment(Guid Id,string Name,string Body,DateTime At,bool CanRemove);
    internal sealed record Page(List<Comment> Items,bool More);

    internal static async Task<Page?> Read(NpgsqlDataSource db,Guid mission,Guid? user,bool moderator,int offset,CancellationToken ct)
    {
        const int limit=20;
        await using var command=db.CreateCommand("""
            SELECT c.id,c.name,c.body,c.created_at,c.user_id=$2 FROM gc.catalog_missions m
            LEFT JOIN LATERAL (
                SELECT t.id,coalesce(nullif(p.display_name,''),'GC member') AS name,t.body,t.created_at,t.user_id
                FROM gc.mission_reviews r JOIN gc.mission_review_comments t USING(catalog_id,user_id)
                JOIN gc.users u ON u.id=t.user_id AND u.moderation_state='active'
                LEFT JOIN gc.account_preferences p ON p.user_id=t.user_id
                WHERE t.removed_at IS NULL AND (r.catalog_id=m.id OR r.scenario_guid=upper(nullif(m.scenario_guid,'')))
                ORDER BY t.created_at DESC,t.id LIMIT 21 OFFSET $3
            ) c ON true WHERE m.id=$1 AND m.listed
            ORDER BY c.created_at DESC,c.id
            """);
        command.Parameters.AddWithValue(mission);
        command.Parameters.AddWithValue(user??Guid.Empty);
        command.Parameters.AddWithValue(offset);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var items=new List<Comment>();
        do
        {
            if (reader.IsDBNull(0)) break;
            if (items.Count==limit) return new(items,true);
            items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetDateTime(3),
                moderator || reader.GetBoolean(4)));
        } while(await reader.ReadAsync(ct));
        return new(items,false);
    }

    internal static async Task<bool> Remove(NpgsqlDataSource db,Guid mission,Guid comment,Guid user,bool moderator,CancellationToken ct)
    {
        await using var command=db.CreateCommand("""
            UPDATE gc.mission_review_comments c SET removed_at=now(),removed_by=$3
            FROM gc.mission_reviews r,gc.catalog_missions m
            WHERE c.id=$2 AND c.removed_at IS NULL AND (c.user_id=$3 OR $4)
                AND r.catalog_id=c.catalog_id AND r.user_id=c.user_id
                AND m.id=$1 AND m.listed AND (m.id=r.catalog_id OR r.scenario_guid=upper(nullif(m.scenario_guid,'')))
            """);
        command.Parameters.AddWithValue(mission);
        command.Parameters.AddWithValue(comment);
        command.Parameters.AddWithValue(user);
        command.Parameters.AddWithValue(moderator);
        return await command.ExecuteNonQueryAsync(ct)==1;
    }
}
