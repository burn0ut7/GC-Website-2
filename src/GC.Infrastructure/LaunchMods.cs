using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public sealed record LaunchMods(bool Standard, string[] Include, string[] Exclude, string[] Optional)
{
    public sealed record Pack(string Label, Dictionary<string,string> Mods);
    public static readonly Dictionary<string,Pack> Packs = new()
    {
        ["standard"] = new("Standard GC", new() {
            ["623555110E2B2CA1"]="Global Conflicts CORE Dev",
            ["6A115D5DFF7ED870"]="Global Conflicts Lobby Dev"
        }),
        ["prop"] = new("Prop Hunt", new() { ["BC87355FAD000001"]="Prop Hunt" }),
        ["ww2"] = new("World War II", new() { ["66FD25011BDDFB61"]="Operation Fubar WW2 factions" })
    };

    public static string[] Protected(bool gc, string? owner, string? terrain, string[] dependencies) =>
        (gc ? new[] {"62D55563549DA97C","623555110E2B2CA1","6A115D5DFF7ED870"} : Array.Empty<string>())
        .Concat(dependencies).Append(owner).Append(terrain).Where(Valid)
        .Select(id=>id!.ToUpperInvariant()).Distinct().Order().ToArray();

    static bool Valid(string? id) => id is {Length:16} && id.All(Uri.IsHexDigit) &&
        id.ToUpperInvariant() is not ("5614BBCCBB55ED1C" or "58D0FB3206B6F859" or "6566A2D70498DA6B" or "6B8E05204D634FA9");

    public static async Task<Dictionary<string,string>?> Baseline(NpgsqlConnection connection,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT launch_mods FROM gc.game_host_status WHERE checked_at>now()-interval '2 minutes'",connection,tx);
        return await cmd.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<Dictionary<string,string>>(json) : null;
    }

    public static async Task<string[]> Library(NpgsqlConnection connection,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand($"""
            SELECT DISTINCT unnest({MissionCatalog.AddonRootsSql}) FROM gc.catalog_missions m
            WHERE m.available AND m.listed
            """,connection,tx);
        var ids=Packs.Values.SelectMany(p=>p.Mods.Keys).Append(MissionSelection.UnavailableLaunchAddon).ToHashSet();
        if(await Baseline(connection,tx,ct) is {} baseline) ids.UnionWith(baseline.Keys.Where(Valid));
        await using var row=await cmd.ExecuteReaderAsync(ct);
        while(await row.ReadAsync(ct)) if(Valid(row.GetString(0))) ids.Add(row.GetString(0));
        return ids.Order().ToArray();
    }

    public object Resolve(string[] roots,string[] locked,string[] library)
    {
        var allowed=library.Concat(roots).Concat(locked).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] Normalize(string[] values)
        {
            if(values is null || values.Length>256 || values.Any(id=>!Valid(id)||!allowed.Contains(id)))
                throw new ArgumentException("Unknown mod or invalid selection. Refresh the mission and try again.");
            return values.Select(id=>id.ToUpperInvariant()).Distinct().Order().ToArray();
        }
        var include=Normalize(Include);
        var exclude=Normalize(Exclude);
        var optional=Normalize(Optional);
        if(exclude.Intersect(include).Any() || locked.Intersect(exclude.Concat(optional)).Any() ||
            optional.Except(include.Concat(roots).Except(exclude)).Any())
            throw new ArgumentException("Keep the scenario, terrain and their dependencies enabled. Optional mods must be selected.");
        return new { standard=Standard, include, exclude, optional, protectedIds=locked };
    }
}
