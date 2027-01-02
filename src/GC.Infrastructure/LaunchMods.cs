using System.Text.Json;
using Npgsql;

namespace GC.Infrastructure;

public sealed record LaunchMods(bool Standard, string[] Include, string[] Exclude, string[] Optional, string? ScenarioId=null, string? Revision=null, SortedDictionary<string,string>? Versions=null, Guid? VersionRevision=null)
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

    public static async Task<Dictionary<string,Pack>> AllPacks(NpgsqlConnection connection,NpgsqlTransaction? tx,CancellationToken ct)
    {
        var packs = new Dictionary<string,Pack>(Packs);
        await using var cmd = new NpgsqlCommand("SELECT id,label,mod_ids FROM gc.launch_packs ORDER BY label",connection,tx);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
            packs.Add(rows.GetGuid(0).ToString(),new(rows.GetString(1),rows.GetFieldValue<string[]>(2).ToDictionary(id=>id)));
        return packs;
    }

    public sealed record NewPack(string Label,string[] ModIds);
    public static async Task<Guid> SavePack(NpgsqlDataSource db, NewPack pack, Guid creator, CancellationToken ct)
    {
        var label=pack.Label?.Trim();
        if(string.IsNullOrEmpty(label) || label.Length>60 || label.Any(char.IsControl) ||
            Packs.Values.Any(p=>p.Label.Equals(label,StringComparison.OrdinalIgnoreCase)) ||
            label.Equals("Mission only",StringComparison.OrdinalIgnoreCase) ||
            pack.ModIds is not {Length: >0 and <=128} || pack.ModIds.Any(id=>!Valid(id)))
            throw new ArgumentException("Choose a unique pack name and 1–128 Workshop mods.");
        await using var cmd=db.CreateCommand("""
            INSERT INTO gc.launch_packs(id,label,mod_ids,creator) VALUES ($1,$2,$3,$4)
            ON CONFLICT DO NOTHING RETURNING id
            """);
        cmd.Parameters.AddWithValue(Guid.NewGuid());
        cmd.Parameters.AddWithValue(label);
        cmd.Parameters.AddWithValue(pack.ModIds.Select(id=>id.ToUpperInvariant()).Distinct().ToArray());
        cmd.Parameters.AddWithValue(creator);
        return await cmd.ExecuteScalarAsync(ct) is Guid id ? id : throw new ArgumentException("That pack name is already taken.");
    }

    public static string[] Protected(bool gc, string? owner, string? terrain, string[] dependencies) =>
        (gc ? new[] {"62D55563549DA97C","623555110E2B2CA1","6A115D5DFF7ED870"} : Array.Empty<string>())
        .Concat(dependencies).Append(owner).Append(terrain).Where(Valid)
        .Select(id=>id!.ToUpperInvariant()).Distinct().Order().ToArray();

    public static bool Valid(string? id) => id is {Length:16} && id.All(Uri.IsHexDigit) &&
        id.ToUpperInvariant() is not ("5614BBCCBB55ED1C" or "58D0FB3206B6F859" or "6566A2D70498DA6B" or "6B8E05204D634FA9");

    public sealed record ModLibrary(string[] Ids,Dictionary<string,string>? Baseline,Dictionary<string,string>? Installed,Dictionary<string,Pack> Choices);

    public static async Task<ModLibrary> Library(NpgsqlConnection connection,NpgsqlTransaction? tx,CancellationToken ct)
    {
        Dictionary<string,string>? baseline=null,installed=null;
        await using var host=new NpgsqlCommand("SELECT launch_mods,installed_mods FROM gc.game_host_status WHERE checked_at>now()-interval '2 minutes'",connection,tx);
        await using(var status=await host.ExecuteReaderAsync(ct))
        {
            if(await status.ReadAsync(ct))
            {
                if(!status.IsDBNull(0))baseline=JsonSerializer.Deserialize<Dictionary<string,string>>(status.GetString(0));
                if(!status.IsDBNull(1))installed=JsonSerializer.Deserialize<Dictionary<string,string>>(status.GetString(1));
            }
        }
        await using var cmd=new NpgsqlCommand($"""
            SELECT DISTINCT unnest({MissionCatalog.AddonRootsSql}) FROM gc.catalog_missions m
            WHERE m.available AND m.listed
            """,connection,tx);
        var choices=await AllPacks(connection,tx,ct);
        var ids=choices.Values.SelectMany(p=>p.Mods.Keys).ToHashSet();
        if(baseline!=null)ids.UnionWith(baseline.Keys.Where(Valid));
        if(installed!=null)ids.UnionWith(installed.Keys.Where(Valid));
        await using var row=await cmd.ExecuteReaderAsync(ct);
        while(await row.ReadAsync(ct)) if(Valid(row.GetString(0))) ids.Add(row.GetString(0));
        return new(ids.Order().ToArray(),baseline,installed,choices);
    }

    public sealed record SharedVersions(Guid Revision, SortedDictionary<string,string> Pins)
    {
        public static async Task<SharedVersions> Read(NpgsqlConnection connection,NpgsqlTransaction? tx,Guid server,CancellationToken ct)
        {
            await using var cmd = new NpgsqlCommand("SELECT revision,versions FROM gc.launch_versions WHERE server_id=$1",connection,tx);
            cmd.Parameters.AddWithValue(server);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new(Guid.Empty,new());
            return new(reader.GetGuid(0),JsonSerializer.Deserialize<SortedDictionary<string,string>>(reader.GetString(1))!);
        }

        public async Task Save(NpgsqlConnection connection,NpgsqlTransaction tx,Guid server,Guid request,CancellationToken ct)
        {
            if (Revision == Guid.Empty && Pins.Count == 0) return;
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO gc.launch_versions(server_id,revision,versions) VALUES ($1,$2,$3)
                ON CONFLICT (server_id) DO UPDATE SET revision=excluded.revision,versions=excluded.versions
                WHERE gc.launch_versions.versions<>excluded.versions
                """,connection,tx);
            cmd.Parameters.AddWithValue(server);
            cmd.Parameters.AddWithValue(request);
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb,JsonSerializer.Serialize(Pins));
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public object Resolve(string[] roots,string[] locked,string[] library, IEnumerable<string>? baseline=null, SharedVersions? shared=null)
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
        var versions = new SortedDictionary<string,string>(StringComparer.Ordinal);
        var active = roots.Concat(locked).Concat(include).Concat(Standard ? baseline ?? [] : [])
            .Except(exclude,StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Versions is { Count: > 0 })
        {
            if (Versions.Count > 256) throw new ArgumentException("Select at most 256 mod versions.");
            foreach (var (id,version) in Versions)
            {
                if (!Valid(id) || !active.Contains(id) || version is not { Length: >0 and <=32 } ||
                    !System.Text.RegularExpressions.Regex.IsMatch(version,@"\A[0-9]+(?:\.[0-9]+){1,3}\z") ||
                    !versions.TryAdd(id.ToUpperInvariant(),version))
                    throw new ArgumentException("Enter one numeric version per selected mod, such as 1.0.19.");
            }
        }
        if (shared != null)
        {
            if (VersionRevision is Guid seen)
            {
                if (seen != shared.Revision)
                    throw new ArgumentException("Another operator changed the shared mod versions. Reopen Load mission to review them.");
                // The editor sends all active versions. An empty field clears only that selected mod.
                foreach (var id in active) shared.Pins.Remove(id.ToUpperInvariant());
                foreach (var pin in versions) shared.Pins[pin.Key] = pin.Value;
            }
            else
            {
                // Automatic launches and older clients inherit pins without editing shared settings.
                foreach (var pin in shared.Pins)
                    if (active.Contains(pin.Key)) versions.TryAdd(pin.Key,pin.Value);
            }
        }
        return new { standard=Standard, include, exclude, optional, protectedIds=locked, versions };
    }
}
