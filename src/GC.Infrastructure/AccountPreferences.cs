using Npgsql;

namespace GC.Infrastructure;

public sealed record AccountPreferences(string DisplayName = "", string TimeZone = "local",
    string ClockFormat = "auto", int VideoVolume = 25, bool ReduceMotion = false)
{
    public AccountPreferences Validated()
    {
        if (TimeZone is not ("local" or "UTC" or "Europe/Berlin")
            || ClockFormat is not ("auto" or "12h" or "24h") || VideoVolume is < 0 or > 100)
            throw new ArgumentException("Invalid account preferences.");
        return this;
    }

    public static async Task<AccountPreferences> Read(NpgsqlDataSource database, Guid user, CancellationToken token)
    {
        await using var command = database.CreateCommand("SELECT display_name,time_zone,clock_format,video_volume,reduce_motion FROM gc.account_preferences WHERE user_id=$1");
        command.Parameters.AddWithValue(user);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetInt32(3),reader.GetBoolean(4))
            : new();
    }

    public static async Task<AccountPreferences> Save(NpgsqlDataSource database, Guid user, AccountPreferences value, CancellationToken token)
    {
        value = value.Validated();
        await using var command = database.CreateCommand("""
            UPDATE gc.account_preferences SET time_zone=$2,clock_format=$3,video_volume=$4,reduce_motion=$5
            WHERE user_id=$1 RETURNING display_name
            """);
        command.Parameters.AddWithValue(user);
        command.Parameters.AddWithValue(value.TimeZone); command.Parameters.AddWithValue(value.ClockFormat);
        command.Parameters.AddWithValue(value.VideoVolume); command.Parameters.AddWithValue(value.ReduceMotion);
        var name = await command.ExecuteScalarAsync(token) as string ?? throw new InvalidOperationException("Missing account preferences.");
        return value with { DisplayName = name };
    }
}
