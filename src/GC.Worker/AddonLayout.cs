using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using GC.Infrastructure;

namespace GC.Worker;

internal static class AddonLayout
{
    private sealed record Fragment(string sha512,int size,List<long> offsets);
    static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexStringLower(SHA512.HashData(data));

    internal static byte[] Manifest(byte[] data,List<(long Start,int Size)> ranges)
    {
        var unique=new Dictionary<string,Fragment>();
        using var tail=IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        int pos=0,gaps=0;
        foreach(var (start,length) in ranges.OrderBy(x=>x.Start))
        {
            var offset=checked((int)start);
            if(offset<pos || length<=0 || length>data.Length-offset)throw new InvalidDataException("Invalid PAK block.");
            tail.AppendData(data,pos,offset-pos);
            gaps+=offset-pos;
            var hash=Hash(data.AsSpan(offset,length));
            if(!unique.TryGetValue(hash,out var entry))unique[hash]=entry=new(hash,length,[]);
            entry.offsets.Add(start);
            pos=offset+length;
        }
        tail.AppendData(data,pos,data.Length-pos);
        gaps+=data.Length-pos;
        var remainder=gaps>0?new Fragment(Convert.ToHexStringLower(tail.GetHashAndReset()),gaps,[-1]):null;
        return JsonSerializer.SerializeToUtf8Bytes(new {version=1,size=data.Length,sha512=Hash(data),remainder,fragments=unique.Values});
    }

    // Build from the server's installed item identity. The local revision has its own number.
    internal static void Prepare(string existing,string stage,string version,WorkshopMod mod,string? destination=null)
    {
        var meta=JsonNode.Parse(File.ReadAllText(Path.Combine(existing,"meta")))!;
        var item=meta["meta"]!;
        var server=JsonNode.Parse(File.ReadAllText(Path.Combine(existing,"ServerData.json")))!;
        var original=item["versions"]![(int)item["selectedRev"]!]!;
        if((string?)item["id"]!=mod.Id || (string?)server["id"]!=mod.Id ||
            (string?)server["revision"]?["version"]!=(string?)original["version"] ||
            (string?)original["version"]==version || (bool?)original["corrupted"]==true)
            throw new InvalidDataException("Inconsistent installed addon identity.");
        var blocks=new List<(long,int)>();
        ReleasePackage.Check(stage,mod,(start,length)=>blocks.Add((start,length)));
        var files=new JsonArray();
        long total=0;
        foreach(var name in new[]{"thumbnail.png","addon.gproj","data.pak","resourceDatabase.rdb"})
        {
            var file=Path.Combine(stage,name);
            if(name=="thumbnail.png" && !File.Exists(file))continue;
            var data=File.ReadAllBytes(file);
            if(data.Length==0)throw new InvalidDataException("Empty package file.");
            total+=data.Length;
            var manifest=Manifest(data,name=="data.pak"?blocks:[(0,data.Length)]);
            File.WriteAllBytes(file+"_"+version+"_manifest.json",manifest);
            files.Add(new JsonObject {["isCorrupted"]=false,["isDownloaded"]=true,["size"]=data.Length,
                ["downloadedSize"]=0,["filePath"]=Path.Combine(destination??existing,name).Replace('\\','/'),["updatedAt"]="",["name"]=name});
        }
        var revision=server["revision"]!;
        revision["version"]=version;
        revision["changelog"]="GC server build";
        revision["corrupted"]=false;
        var selected=revision.DeepClone();
        selected["package"]=new JsonObject {["totalSize"]=total,["files"]=files};
        item["versions"]=new JsonArray(selected);
        item["selectedRev"]=0;
        File.WriteAllText(Path.Combine(stage,"meta"),meta.ToJsonString());
        File.WriteAllText(Path.Combine(stage,"ServerData.json"),server.ToJsonString());
    }
}
