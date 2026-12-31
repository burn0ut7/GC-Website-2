using Npgsql;

namespace GC.Infrastructure;

public static class DiscordMemberRoles
{
    public sealed record Membership(bool Member, string[] RoleIds, DateTime? ChangedAt, string DisplayName);

    public static async Task<Membership?> Read(NpgsqlDataSource db, string guild, string subject,
        DateTime since, CancellationToken token)
    {
        await using var query = db.CreateCommand("""
            SELECT r.member,r.role_ids,r.changed_at,p.display_name FROM gc.external_identities e
            JOIN gc.discord_member_roles r ON r.user_id=e.user_id AND r.subject=e.subject
            JOIN gc.account_preferences p ON p.user_id=e.user_id
            WHERE e.provider='discord' AND e.subject=$1 AND r.guild_id=$2 AND r.observed_at >= $3
            """);
        query.Parameters.AddWithValue(subject);
        query.Parameters.AddWithValue(guild);
        query.Parameters.AddWithValue(since);
        await using var reader = await query.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetBoolean(0), reader.GetFieldValue<string[]>(1),
            reader.IsDBNull(2) ? null : reader.GetDateTime(2), reader.GetString(3)) : null;
    }

    public sealed record Observation(string Subject,bool Member,string[] Roles,string? Nickname,string? Name);

    public static Task Save(NpgsqlDataSource db,string guild,string subject,bool member,IEnumerable<string> roles,
        DateTime observed,CancellationToken token,string? nickname,string? accountName)
        => SaveMany(db,guild,[new(subject,member,roles.Where(id=>id!=guild).Distinct().Order(StringComparer.Ordinal).ToArray(),
            nickname,accountName)],observed,token);

    public static async Task SaveMany(NpgsqlDataSource db,string guild,IReadOnlyList<Observation> members,
        DateTime observed,CancellationToken token)
    {
        if (members.Count==0) return;
        // Never let an older startup scan overwrite an event received during that scan.
        await using var query = db.CreateCommand("""
            WITH people AS MATERIALIZED (
                SELECT e.user_id,i.* FROM jsonb_to_recordset($2::jsonb)
                    AS i(subject text,member boolean,roles text[],nickname text,name text)
                JOIN gc.external_identities e ON e.provider='discord' AND e.subject=i.subject
            ), observed_member AS (
                INSERT INTO gc.discord_member_roles AS r (guild_id,user_id,subject,member,role_ids,observed_at)
                SELECT $1,user_id,subject,member,roles,$3 FROM people ORDER BY user_id
                ON CONFLICT (guild_id,user_id) DO UPDATE SET subject=excluded.subject,member=excluded.member,
                    role_ids=excluded.role_ids,observed_at=excluded.observed_at,
                    changed_at=CASE WHEN r.subject<>excluded.subject THEN NULL
                        WHEN (r.member,r.role_ids) IS DISTINCT FROM (excluded.member,excluded.role_ids)
                        THEN excluded.observed_at ELSE r.changed_at END
                WHERE excluded.observed_at >= r.observed_at
                RETURNING user_id)
            UPDATE gc.account_preferences p SET discord_nickname=i.nickname,
                discord_account_name=coalesce(i.name,p.discord_account_name)
            FROM observed_member m JOIN people i USING(user_id) WHERE p.user_id=m.user_id AND
                (p.discord_nickname IS DISTINCT FROM i.nickname OR (i.name IS NOT NULL AND p.discord_account_name IS DISTINCT FROM i.name))
            """);
        query.Parameters.AddWithValue(guild);
        query.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(members,System.Text.Json.JsonSerializerOptions.Web));
        query.Parameters.AddWithValue(observed);
        await query.ExecuteNonQueryAsync(token);
    }
}
