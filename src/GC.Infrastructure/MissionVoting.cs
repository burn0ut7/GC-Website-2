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
        var tags = Short(string.Join(" · ", reader.GetFieldValue<string[]>(5)), 180);
        string row;
        do
        {
            row = JsonSerializer.Serialize(new {
            id = reader.GetGuid(0).ToString(),
            scenario = "{" + reader.GetString(1) + "}" + reader.GetString(2),
            name = Short(reader.GetString(3), 100),
            maxPlayers = reader.IsDBNull(9) ? (int?)null : reader.GetInt32(9),
            minPlayers = !reader.IsDBNull(10) && int.TryParse(reader.GetString(10), out var minimum) ? (int?)minimum : null,
            description,
            tags,
            thumbnail = Short(reader.GetString(6), 512),
            plays = reader.GetInt64(7).ToString(System.Globalization.CultureInfo.InvariantCulture),
            lastPlayed = reader.IsDBNull(8) ? "Never played" :
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8)).UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'",
                    System.Globalization.CultureInfo.InvariantCulture)
            }, Json);
            if (Encoding.UTF8.GetByteCount(row) <= 3600) break;
            description = Short(description, Math.Max(1, description.Length / 2));
            tags = Short(tags, Math.Max(1, tags.Length / 2));
        } while (description.Length > 1 || tags.Length > 1);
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
