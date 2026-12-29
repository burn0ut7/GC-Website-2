using System.Text.Json;
using System.Text;
using System.Text.Encodings.Web;
using Npgsql;

namespace GC.Infrastructure;

/// <summary>Bounded server-only projection of the existing catalogue; gameplay owns ballots.</summary>
public static class MissionVoting
{
    internal const string LocalRepository = "Global-Conflicts-ArmA/gc-reforger-missions";
    internal static readonly string Eligible = $$"""
        m.listed AND m.available AND m.scenario_guid ~ '^[0-9A-F]{16}$'
        AND m.scenario_path LIKE '%.conf'
        AND coalesce(m.metadata->'data'->>'missionType','') <> 'BROKEN'
        AND (lower(m.repository)<>'global-conflicts-arma/gc-reforger-missions' OR {{MissionCatalog.VerifiedRuntimeSql}})
        """;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static string Card(NpgsqlDataReader reader)
    {
        // Individual JSON records are also the bounded game RPC unit.
        var description = Short(reader.GetString(4), 600);
        var tags = Short(string.Join(" · ", reader.GetFieldValue<string[]>(17)), 240);
        var mods = Short(string.Join(", ", reader.GetFieldValue<string[]>(18).Order(StringComparer.OrdinalIgnoreCase)), 1400);
        string row;
        do
        {
            row = JsonSerializer.Serialize(new {
            id = reader.GetGuid(0).ToString(),
            scenario = "{" + reader.GetString(1) + "}" + reader.GetString(2),
            name = Short(reader.GetString(3), 100),
            author = Short(reader.GetString(15), 100),
            missionType = reader.IsDBNull(16) ? "" : reader.GetString(16),
            maxPlayers = reader.IsDBNull(20) ? (int?)null : reader.GetInt32(20),
            minPlayers = reader.IsDBNull(19) ? (int?)null : reader.GetInt32(19),
            mods,
            description,
            tags,
            thumbnail = Short(reader.GetString(6), 512),
            plays = reader.GetInt64(7).ToString(System.Globalization.CultureInfo.InvariantCulture),
            lastPlayed = !reader.IsDBNull(21) ? reader.GetString(21) :
                reader.IsDBNull(8) ? (reader.GetBoolean(22) ? "Activity unconfirmed" : "No recorded plays") :
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8)).UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'",
                    System.Globalization.CultureInfo.InvariantCulture)
            }, Json);
            if (Encoding.UTF8.GetByteCount(row) <= 3600) break;
            if (mods.Length > description.Length)
            {
                mods = Short(mods, Math.Max(1, mods.Length / 2));
                continue;
            }
            description = Short(description, Math.Max(1, description.Length / 2));
            tags = Short(tags, Math.Max(1, tags.Length / 2));
        } while (mods.Length > 1 || description.Length > 1 || tags.Length > 1);
        if (Encoding.UTF8.GetByteCount(row) > 3600) throw new InvalidDataException("Voting record exceeds transport limit");
        return row;
    }

    private static string Short(string value, int limit)
    {
        if (value.Length <= limit) return value;
        var end = limit - 1;
        if (end > 0 && char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + "…";
    }
}
