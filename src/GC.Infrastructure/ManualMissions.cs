using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class ManualMissions
{
    public sealed record Input(string Name, string ScenarioId, string[] ModIds, string? MissionType = null, int? MaxPlayers = null);

    public static async Task<Guid> Create(NpgsqlDataSource db, Input input, Guid creator, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        var type = input.MissionType?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200 || name.Any(char.IsControl) ||
            type?.Length > 60 || type?.Any(char.IsControl) == true || input.MaxPlayers is <= 0 or > 10000)
            throw new ArgumentException("Check the mission name, type and player count.");
        var scenario = input.ScenarioId?.Trim().Replace('\\','/') ?? "";
        var path = scenario.Length > 18 ? scenario[18..] : "";
        if (scenario.Length is < 24 or > 512 || scenario[0] != '{' || scenario[17] != '}' ||
            !scenario[1..17].All(Uri.IsHexDigit) || !path.EndsWith(".conf", StringComparison.OrdinalIgnoreCase) ||
            path.Any(c => char.IsControl(c) || "{}:\"<>|?*".Contains(c)) ||
            path.Split('/').Any(part => part.Trim() is "" or "." or ".."))
            throw new ArgumentException("Enter a scenario ID like {0123456789ABCDEF}Missions/Example.conf.");
        if (input.ModIds is null || input.ModIds.Length > 128 ||
            input.ModIds.Any(id => id is not { Length: 16 } || !id.All(Uri.IsHexDigit)))
            throw new ArgumentException("Provide up to 128 Workshop mod IDs, each with 16 hexadecimal characters.");
        var mods = input.ModIds.Select(id => id.ToUpperInvariant()).Distinct().ToArray();
        var metadata = JsonSerializer.Serialize(new { creator, data = new {
            sourceKind = "manual", missionType = string.IsNullOrEmpty(type) ? null : type, requiredAddonIds = mods
        }});
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));
        await using var query = db.CreateCommand("""
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,max_players,metadata,source_hash)
            SELECT $1,'local/manual',$2,'',$3,$4,'','',ARRAY['Manual'],$5,$6::jsonb,$7
            WHERE NOT EXISTS (SELECT 1 FROM gc.catalog_missions WHERE scenario_guid=$2 AND listed)
            ON CONFLICT DO NOTHING RETURNING id
            """);
        query.Parameters.AddWithValue(Guid.NewGuid());
        query.Parameters.AddWithValue(scenario[1..17].ToUpperInvariant());
        query.Parameters.AddWithValue(path);
        query.Parameters.AddWithValue(name);
        query.Parameters.AddWithValue(NpgsqlDbType.Integer, (object?)input.MaxPlayers ?? DBNull.Value);
        query.Parameters.AddWithValue(metadata);
        query.Parameters.AddWithValue(hash);
        return await query.ExecuteScalarAsync(ct) is Guid id ? id :
            throw new ArgumentException("That scenario is already in the mission catalog.");
    }
}
