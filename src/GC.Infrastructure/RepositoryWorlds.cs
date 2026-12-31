using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GC.Infrastructure;

public sealed record MissionTerrain(string Name, string? AddonId);
public sealed record RepositoryMissionFacts(string Version, MissionTerrain? Terrain, string[] PackDependencies, string? ResolvedWorld=null, string? OwnerId=null);

// Resolve world identities from the same commit as the mission header. A resource hint
// may retain an old filename after a world is moved or renamed.
internal sealed class RepositoryWorlds
{
    private readonly Dictionary<string,string> files;
    private readonly Func<string,Task<string>> read;
    private readonly Lazy<Task<ILookup<string,string>>> identities;
    private readonly ConcurrentDictionary<string,Lazy<Task<string>>> blobs = new();
    private readonly Lazy<Task<string[]>> dependencies;
    public string Version { get; }

    public RepositoryWorlds(Dictionary<string,string> files, Func<string,Task<string>> read, CancellationToken ct)
    {
        this.files=files;
        this.read=read;
        var inputs=files.Where(f=>f.Key.EndsWith(".ent",StringComparison.OrdinalIgnoreCase) ||
            f.Key.EndsWith(".ent.meta",StringComparison.OrdinalIgnoreCase) || MissionMapLayers.Candidate(f.Key) || f.Key=="addon.gproj").OrderBy(f=>f.Key,StringComparer.Ordinal);
        Version=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("5\n"+string.Join('\n',inputs.Select(f=>f.Value+":"+f.Key)))));
        identities=new(async ()=>{
            var byId=new ConcurrentBag<(string Id,string Path)>();
            await Parallel.ForEachAsync(files.Keys.Where(p=>p.EndsWith(".ent.meta",StringComparison.OrdinalIgnoreCase)),
                new ParallelOptions { MaxDegreeOfParallelism=4,CancellationToken=ct }, async (p,_)=>{
                    var id=Regex.Match(await Blob(p),"""(?m)^\s*Name\s+"\{([0-9A-Fa-f]{16})\}""");
                    if(id.Success && files.ContainsKey(p[..^5]))byId.Add((id.Groups[1].Value,p[..^5]));
                });
            return byId.ToLookup(pair=>pair.Id,pair=>pair.Path,StringComparer.OrdinalIgnoreCase);
        });
        dependencies=new(async ()=>files.ContainsKey("addon.gproj")
            ? MissionConfig.Read(await Blob("addon.gproj")).Array("Dependencies")
                .Where(id=>Regex.IsMatch(id,"^[A-Fa-f0-9]{16}$") && !id.Equals("58D0FB3206B6F859",StringComparison.OrdinalIgnoreCase))
                .Select(id=>id.ToUpperInvariant()).Distinct().ToArray() : []);
    }

    private Task<string> Blob(string path)=>blobs.GetOrAdd(files[path],_=>new Lazy<Task<string>>(()=>read(path))).Value;

    public async Task<RepositoryMissionFacts> Resolve(CatalogMission mission)
    {
        var index=await identities.Value;
        var world=mission.Metadata.GetProperty("world").GetString()!;
        MissionTerrain? terrain=null;
        string? resolvedWorld=null;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(seen.Add(world) && seen.Count<=32)
        {
            var resource=Regex.Match(world,@"^(?:\{([0-9a-fA-F]{16})\})?(.+\.ent)$",RegexOptions.IgnoreCase);
            if(!resource.Success)break;
            var id=resource.Groups[1].Value;
            var hint=resource.Groups[2].Value.Replace('\\','/');
            string? path;
            if(id.Length>0)
            {
                var matches=index[id].ToArray();
                path=matches.Length==1 ? matches[0] : matches.FirstOrDefault(p=>p.Equals(hint,StringComparison.OrdinalIgnoreCase));
                if(matches.Length>1 && path is null)break;
            }
            else path=files.Keys.FirstOrDefault(p=>p.Equals(hint,StringComparison.OrdinalIgnoreCase));
            if(path is null)
            {
                terrain=Terrain(id,hint,seen.Count>1);
                break;
            }
            if(seen.Count==1 && id.Length>0)resolvedWorld="{"+id+"}"+path;
            var parent=Regex.Match(await Blob(path),"(?m)^\\s*Parent\\s*\"([^\"]+)\"");
            if(!parent.Success)break;
            world=parent.Groups[1].Value;
        }
        var ownerId=files.ContainsKey("addon.gproj") ? MissionConfig.Read(await Blob("addon.gproj")).Text("GUID") : null;
        return new(Version,terrain,await dependencies.Value,resolvedWorld,ownerId);
    }

    public async Task<CatalogMission> WithWorldData(CatalogMission mission)
    {
        var facts=await Resolve(mission);
        var layers=new System.Text.Json.Nodes.JsonArray();
        string? hash=null;
        if(facts.ResolvedWorld is {} resource)
        {
            var path=resource[(resource.IndexOf('}')+1)..];
            var prefix=path[..^4]+"_Layers/";
            var paths=files.Keys.Where(p=>p.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) && MissionMapLayers.Candidate(p)).Order().ToArray();
            hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("briefing-source-v3\n"+string.Join('\n',paths.Select(p=>p+":"+files[p])))));
            if(hash==mission.BriefingHash && mission.BriefingLayers!=null) return mission with {RepositoryFacts=facts};
            foreach(var file in paths)
            {
                try { MissionMapLayers.Append(layers, await Blob(file)); }
                catch(InvalidDataException) { /* Unresolved or non-text layer. */ }
            }
        }
        return mission with { RepositoryFacts=facts, BriefingLayers=facts.ResolvedWorld is null ? null : layers, BriefingHash=hash };
    }

    private static MissionTerrain? Terrain(string id,string path,bool inherited)
    {
        // Public terrain names and verified Workshop owners of external world resources.
        return id.ToUpperInvariant() switch {
            "853E92315D1D9EFE" or "55A3176BBDD01AAE"=>new("Everon",null),
            "A9806AF617972E97"=>new("Arland",null), "1EA95DAE3230BEB0"=>new("Kolguyev",null),
            "0B0E5F359C1633C7"=>new("Anizay","6266DCA9193C705E"), "07A73E60588E08E0"=>new("Takistan","615EEBD9BDFEEE9B"),
            "0DF4A7D59D520189"=>new("Al Hadra","68957914EA45BA6C"), "31A1248EA401F22C"=>new("Ruha","653CB36244ADBE0F"),
            "7A888BF1C248E2E6"=>new("Bystrany","6626CB89B6B9C913"), "E9D1005D38015A3C"=>new("Bystrany","623555110E2B2CA0"),
            "82534E871DC30A85"=>new("Bad Orb","64A51967EC407267"), "B70B908EF90E5F3A"=>new("Kunar","5C9691EA7FD7A79F"),
            "C1B4240FA0FDEB8F"=>new("Goose Green","655ACD4D998F6035"), "D2461D4439E1DDB6"=>new("Snake Island","5D2C09EC3A5DF8AD"),
            "FA50B49D2E7A581D"=>new("Zarichne","65EA8C9C25882838"),
            _ when path.Equals("worlds/Eden/Eden.ent",StringComparison.OrdinalIgnoreCase)=>new("Everon",null),
            _ when inherited=>new(Path.GetFileNameWithoutExtension(path).Replace('_',' '),null),
            _=>null
        };
    }
}
