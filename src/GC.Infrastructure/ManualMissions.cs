using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public static class ManualMissions
{
    public sealed record Input(string Name, string ScenarioId, string[] ModIds, string? MissionType = null, int? MaxPlayers = null,
        Profile? Profile=null, Guid? EditId=null, string? Revision=null);
    public sealed record Map(string Label,string ScenarioId);
    public sealed record Profile(string DefaultPack,Map[] Maps,string[] Incompatible,bool Seeder=false,
        bool? DisableThirdPerson=null,string? Description=null,int? PlayerLimit=null);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Profile? Read(string repository,JsonElement data) =>
        repository=="local/manual" && data.TryGetProperty("profile",out var profile)
            ? profile.Deserialize<Profile>(Json) : null;

    public static List<Map> WorkshopMaps(string id,JsonElement list)
    {
        static string? Field(JsonElement item,string key) =>
            item.ValueKind==JsonValueKind.Object && item.TryGetProperty(key,out var field) &&
            field.ValueKind==JsonValueKind.String ? field.GetString()?.Trim() : null;
        var maps=new List<Map>();
        var seen=new HashSet<string>();
        foreach(var entry in list.EnumerateArray())
        {
            if(maps.Count>=512)break;
            if(Field(entry,"ownerId") is {} owner && !owner.Equals(id,StringComparison.OrdinalIgnoreCase))continue;
            string scenario;
            try { scenario=Scenario(Field(entry,"gameId")); }
            catch(ArgumentException) { continue; }
            if(!seen.Add(scenario[..18]))continue;
            var label=Field(entry,"name");
            if(string.IsNullOrEmpty(label) || label.Any(char.IsControl))label=Path.GetFileNameWithoutExtension(scenario[18..]);
            maps.Add(new(label.Length>80 ? label[..80] : label,scenario));
        }
        return maps;
    }

    static string Scenario(string? value)
    {
        var scenario=value?.Trim().Replace('\\','/') ?? "";
        var path=scenario.Length>18 ? scenario[18..] : "";
        if (scenario.Length is < 24 or > 512 || scenario[0] != '{' || scenario[17] != '}' ||
            !scenario[1..17].All(Uri.IsHexDigit) || !path.EndsWith(".conf", StringComparison.OrdinalIgnoreCase) ||
            path.Any(c => char.IsControl(c) || "{}:\"<>|?*".Contains(c)) ||
            path.Split('/').Any(part => part.Trim() is "" or "." or ".."))
            throw new ArgumentException("Enter a scenario ID like {0123456789ABCDEF}Missions/Example.conf.");
        return scenario[..18].ToUpperInvariant()+path;
    }

    public static async Task<Guid> Create(NpgsqlDataSource db, Input input, Guid creator, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        var type = input.MissionType?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200 || name.Any(char.IsControl) ||
            type?.Length > 60 || type?.Any(char.IsControl) == true || input.MaxPlayers is <= 0 or > 10000)
            throw new ArgumentException("Check the mission name, type and player count.");
        var scenario=Scenario(input.ScenarioId);
        var path=scenario[18..];
        if (input.ModIds is null || input.ModIds.Length > 128 ||
            input.ModIds.Any(id => id is not { Length: 16 } || !id.All(Uri.IsHexDigit)))
            throw new ArgumentException("Provide up to 128 Workshop mod IDs, each with 16 hexadecimal characters.");
        var mods = input.ModIds.Select(id => id.ToUpperInvariant()).Distinct().ToArray();
        var profile=input.Profile;
        string[] tags=["Manual"];
        if(profile!=null)
        {
            if(profile.Maps is not {Length: >0 and <=32} ||
                profile.Maps.Any(m=>m==null || string.IsNullOrWhiteSpace(m.Label) || m.Label.Length>80 || m.Label.Any(char.IsControl)) ||
                profile.Incompatible is not {Length: <=128} || profile.Incompatible.Any(id=>!LaunchMods.Valid(id)) ||
                profile.Description?.Length>1000 || input.MaxPlayers>128 || mods.Any(id=>!LaunchMods.Valid(id)))
                throw new ArgumentException("Check map labels, mod IDs, description and player limit (1–128).");
            var maps=profile.Maps.Select(m=>new Map(m.Label.Trim(),Scenario(m.ScenarioId))).ToArray();
            var incompatible=profile.Incompatible.Select(id=>id.ToUpperInvariant()).Distinct().ToArray();
            if(maps[0].ScenarioId!=scenario || maps.DistinctBy(m=>m.ScenarioId[..18]).Count()!=maps.Length ||
                maps.DistinctBy(m=>m.Label,StringComparer.OrdinalIgnoreCase).Count()!=maps.Length ||
                incompatible.Intersect(mods).Any())
                throw new ArgumentException("Use unique maps and labels. Required mods cannot be incompatible.");
            await using var conn=await db.OpenConnectionAsync(ct);
            var packs=await LaunchMods.AllPacks(conn,null,ct);
            if(profile.DefaultPack!="mission" && (string.IsNullOrEmpty(profile.DefaultPack) ||
                !packs.TryGetValue(profile.DefaultPack,out var pack) || incompatible.Intersect(pack.Mods.Keys).Any()))
                throw new ArgumentException("Choose a compatible default pack.");
            profile=profile with {Maps=maps,Incompatible=incompatible,PlayerLimit=input.MaxPlayers};
            tags=profile.Seeder ? ["Game mode","Seeder"] : ["Game mode"];
        }
        else if(input.EditId!=null) throw new ArgumentException("Only game mode profiles can be edited.");
        var metadata = JsonSerializer.Serialize(new { creator, data = new {
            sourceKind = "manual", missionType = string.IsNullOrEmpty(type) ? null : type, requiredAddonIds = mods,profile
        }},Json);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(metadata+name+scenario)));
        if(input.EditId is Guid editId)
        {
            await using var update=db.CreateCommand("""
                UPDATE gc.editable_game_modes SET name=$1,description=$2,tags=$3,max_players=$4,metadata=$5::jsonb,
                    source_hash=$6,updated_at=now()
                WHERE id=$7 AND source_hash=$8 AND scenario_guid=$9 AND scenario_path=$10
                RETURNING id
                """);
            update.Parameters.AddWithValue(name);
            update.Parameters.AddWithValue(profile!.Description??"");
            update.Parameters.AddWithValue(tags);
            update.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)input.MaxPlayers??DBNull.Value);
            update.Parameters.AddWithValue(metadata);
            update.Parameters.AddWithValue(hash);
            update.Parameters.AddWithValue(editId);
            update.Parameters.AddWithValue(input.Revision??"");
            update.Parameters.AddWithValue(scenario[1..17]);
            update.Parameters.AddWithValue(path);
            return await update.ExecuteScalarAsync(ct) is Guid saved ? saved :
                throw new ArgumentException("Profile changed or primary scenario differs. Refresh before editing.");
        }
        await using var query = db.CreateCommand("""
            INSERT INTO gc.catalog_missions(id,repository,scenario_guid,world_guid,scenario_path,name,author,description,tags,max_players,metadata,source_hash)
            SELECT $1,'local/manual',$2,'',$3,$4,'',$8,$9,$5,$6::jsonb,$7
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
        query.Parameters.AddWithValue(profile?.Description??"");
        query.Parameters.AddWithValue(tags);
        return await query.ExecuteScalarAsync(ct) is Guid id ? id :
            throw new ArgumentException("That scenario is already in the mission catalog.");
    }
}
