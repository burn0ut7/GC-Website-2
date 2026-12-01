using Npgsql;

namespace GC.Infrastructure;

public static class Accounts
{
    public readonly record struct LinkedDiscordUser(string Subject, string Name, string? AvatarHash);

    public static async Task<LinkedDiscordUser?> DiscordIdentity(NpgsqlDataSource database, Guid user, CancellationToken token)
    {
        await using var query = database.CreateCommand("SELECT subject,display_name,avatar_hash FROM gc.external_identities WHERE provider='discord' AND user_id=$1");
        query.Parameters.AddWithValue(user);
        await using var reader = await query.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)) : null;
    }

    public static async Task<Guid> SignInDiscord(NpgsqlDataSource database, string subject, string name, CancellationToken token, string? avatarHash = null)
    {
        if (subject.Length is < 1 or > 32 || !subject.All(char.IsAsciiDigit) || name.Length > 200)
            throw new ArgumentException("Invalid Discord identity.");
        if (avatarHash is not null && !System.Text.RegularExpressions.Regex.IsMatch(avatarHash, "^(a_)?[a-f0-9]{32}$"))
            throw new ArgumentException("Invalid Discord avatar.");
        await using var connection = await database.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
        {
            gate.Parameters.AddWithValue("discord:" + subject);
            await gate.ExecuteNonQueryAsync(token);
        }
        await using var lookup = new NpgsqlCommand("SELECT user_id FROM gc.external_identities WHERE provider='discord' AND subject=$1", connection, transaction);
        lookup.Parameters.AddWithValue(subject);
        var existing = await lookup.ExecuteScalarAsync(token);
        var id = existing is Guid user ? user : Guid.NewGuid();
        if (existing is null)
        {
            await using var create = new NpgsqlCommand("INSERT INTO gc.users(id) VALUES ($1)", connection, transaction);
            create.Parameters.AddWithValue(id);
            await create.ExecuteNonQueryAsync(token);
        }
        await using var identity = new NpgsqlCommand("""
            INSERT INTO gc.external_identities(provider, subject, user_id, display_name, avatar_hash) VALUES ('discord', $1, $2, $3, $4)
            ON CONFLICT (provider, subject) DO UPDATE SET display_name=excluded.display_name, avatar_hash=excluded.avatar_hash
            """, connection, transaction);
        identity.Parameters.AddWithValue(subject); identity.Parameters.AddWithValue(id); identity.Parameters.AddWithValue(name);
        identity.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)avatarHash ?? DBNull.Value);
        await identity.ExecuteNonQueryAsync(token);
        if (existing is null)
        {
            await using var reserve = new NpgsqlCommand("""
                INSERT INTO gc.account_preferences(user_id,display_name)
                SELECT $1, normalize(trim($2)) WHERE gc.valid_display_name(normalize(trim($2)), $1)
                ON CONFLICT DO NOTHING
                """, connection, transaction);
            reserve.Parameters.AddWithValue(id);
            reserve.Parameters.AddWithValue(name);
            if (await reserve.ExecuteNonQueryAsync(token) == 0)
            {
                await using var fallback = new NpgsqlCommand("""
                    INSERT INTO gc.account_preferences(user_id,display_name) VALUES ($1,gc.member_name($1))
                    """, connection, transaction);
                fallback.Parameters.AddWithValue(id);
                await fallback.ExecuteNonQueryAsync(token);
            }
        }
        await transaction.CommitAsync(token);
        return id;
    }
}
