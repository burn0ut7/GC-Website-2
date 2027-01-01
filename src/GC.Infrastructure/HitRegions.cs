using System.Text.Json;
using System.Text.Json.Serialization;

namespace GC.Infrastructure;

// Only counts and amounts cross the mission boundary. No target or event IDs.
internal sealed class HitRegions
{
    internal sealed class Region
    {
        public long Dealt { get; set; }
        public long Received { get; set; }
        public double DamageDealt { get; set; }
        public double DamageReceived { get; set; }
        public long Kills { get; set; }
        public long Deaths { get; set; }

        internal void Add(Region other)
        {
            Dealt+=other.Dealt;
            Received+=other.Received;
            DamageDealt+=other.DamageDealt;
            DamageReceived+=other.DamageReceived;
            Kills+=other.Kills;
            Deaths+=other.Deaths;
        }
    }

    private static readonly JsonSerializerOptions Storage=new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault };
    public readonly Dictionary<string,Region> Values=[];
    public int Missions { get; private set; }
    public static bool Known(string? name)=>name is "head" or "upperTorso" or "lowerTorso"
        or "leftArm" or "rightArm" or "leftLeg" or "rightLeg";

    public Region For(string key)
    {
        if(!Values.TryGetValue(key,out var value)) Values[key]=value=new();
        return value;
    }

    public void Include(JsonElement summary,HitRegions? mission=null)
    {
        if(summary.ValueKind!=JsonValueKind.Object)return;
        bool seen=false;
        foreach(var entry in summary.EnumerateObject())
        {
            if(!Known(entry.Name) || entry.Value.ValueKind!=JsonValueKind.Object)continue;
            var r=entry.Value.Deserialize<Region>(Storage);
            if(r==null)continue;
            For(entry.Name).Add(r);
            mission?.For(entry.Name).Add(r);
            seen=true;
        }
        if(seen)Missions++;
    }

    public string? Snapshot()=>Values.Count==0 ? null : JsonSerializer.Serialize(Values,Storage);
}
