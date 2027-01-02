using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using GC.Infrastructure;

namespace GC.Worker;

internal static class ReleasePackage
{
    static readonly string[] LobbyInputs=["addon.gproj","thumbnail.png","Configs","Language","Prefabs","scripts/Game","scripts/GameCode","Sounds","UI","worlds"];
    static bool IncludeRoot(string name)=>!name.StartsWith('.') && name is not ("README.md" or "Broken" or "external" or "AGENTS.md");
    internal static string[] LogPaths(WorkshopMod mod)=>mod.Key=="Lobby"?LobbyInputs:
        [":(exclude,top).*",":(exclude,top)README.md",":(exclude,top)Broken",":(exclude,top)external",":(exclude,top)AGENTS.md"];

    internal static async Task<bool> Changed(ReleaseSource source,WorkshopMod mod,string baseline,string sha,CancellationToken ct)
    {
        if(sha==baseline)return false;
        // A rewritten branch must be investigated before it can overwrite a Workshop item.
        await source.Git(ct,"merge-base","--is-ancestor",baseline,sha);
        var diff=await source.Git(ct,"diff","--name-only","--no-renames","-z",baseline,sha);
        return diff.Split('\0',StringSplitOptions.RemoveEmptyEntries).Any(path=>mod.Key=="Lobby"
            ? LobbyInputs.Any(input=>path==input || path.StartsWith(input+"/",StringComparison.Ordinal))
            : IncludeRoot(path.Split('/')[0]));
    }
    // A documentation or developer-tool commit can advance the branch during
    // a long retry. Still stage and publish exactly the original SHA.
    internal static async Task<bool> StillCurrent(ReleaseSource source,WorkshopMod mod,string approved,string head,CancellationToken ct)
    {
        if(head==approved)return true;
        try {return !await Changed(source,mod,approved,head,ct);}
        catch(IOException){return false;} // rewritten history or an unreadable diff requires review
    }

    public static async Task<string> Stage(ReleaseSource source,WorkshopMod mod,string revision,string root,CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        var archive=Path.Combine(root,"source.zip");
        var stage=Path.Combine(root,"addon");
        if(Directory.Exists(stage))throw new IOException("Use a clean staging directory.");
        try
        {
            var paths=mod.Key=="Lobby" ? LobbyInputs
                : (await source.Git(ct,"ls-tree","--name-only",revision)).Split('\n').Select(s=>s.Trim())
                    .Where(IncludeRoot).ToArray();
            await source.Git(ct,["archive","--format=zip","--output="+archive,revision,"--",..paths]);
            using var zip=ZipFile.OpenRead(archive);
            foreach(var entry in zip.Entries)
            {
                if(entry.Name.Length==0)continue;
                CheckName(entry.FullName,mod);
                if(((entry.ExternalAttributes>>16)&0xf000)==0xa000)throw new InvalidDataException("Symlink in release.");
            }
            zip.ExtractToDirectory(stage);
            var project=Path.Combine(stage,"addon.gproj");
            ReleaseSource.ValidateProject(await File.ReadAllTextAsync(project,ct),mod);
            return project;
        }
        finally {File.Delete(archive);}
    }

    static void CheckName(string path,WorkshopMod mod)
    {
        var name=path.Replace('\\','/').ToLowerInvariant();
        // Existing GC Core Workshop content, also present in the source project.
        if(mod.Key=="Core" && name=="scripts/workbenchgame/pk_addcomponentselectionplugin.c")return;
        if(name.Contains(':')||name.Split('/').Any(p=>p is "" or "." or ".." or "external" or "workbenchgame" or ".git" or ".env" or "gclobby.json" or "lobby2voting.json")
           ||Path.GetExtension(name) is ".dll" or ".bat" or ".ps1" or ".exe" or ".py" or ".cmd" or ".pem" or ".pfx" or ".key")
            throw new InvalidDataException("Forbidden release entry: "+name);
    }

    public static void Check(string packed,WorkshopMod mod)
    {
        var pak=Directory.GetFiles(packed,"*.pak",SearchOption.AllDirectories);
        if(pak.Length==0 || !File.Exists(Path.Combine(packed,"addon.gproj")) ||
            !File.Exists(Path.Combine(packed,"resourceDatabase.rdb")))throw new InvalidDataException("Incomplete package.");
        foreach(var file in Directory.EnumerateFiles(packed,"*.gproj",SearchOption.AllDirectories))
            ReleaseSource.ValidateProject(File.ReadAllText(file),mod);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in pak)
        {
            using var stream=File.OpenRead(file);
            using var reader=new BinaryReader(stream);
            uint Size()=>BinaryPrimitives.ReverseEndianness(reader.ReadUInt32());
            string Tag()=>Encoding.ASCII.GetString(reader.ReadBytes(4));
            if(Tag()!="FORM" || Size()+8L!=stream.Length || Tag()!="PAC1")throw new InvalidDataException("Invalid archive.");
            var tag=Tag();
            if(tag!="HEAD")throw new InvalidDataException("Missing header.");
            while(tag is "HEAD" or "DATA")
            {
                var end=Size()+stream.Position;
                if(tag=="HEAD" && reader.ReadUInt16()!=3)throw new InvalidDataException("Unsupported package version.");
                stream.Position=end;
                tag=Tag();
            }
            if(tag!="FILE" || Size()+stream.Position!=stream.Length)throw new InvalidDataException("Invalid file index.");
            var index=stream.Position;
            void Walk(string prefix,int depth)
            {
                if(depth>64)throw new InvalidDataException();
                var kind=reader.ReadByte();
                var name=prefix+Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadByte()));
                if(kind==0)
                {
                    var count=reader.ReadUInt32();
                    for(var i=0;i<count;i++)Walk(name.Length==0?"":name+"/",depth+1);
                    return;
                }
                if(kind!=1)throw new InvalidDataException();
                CheckName(name,mod);
                seen.Add(name);
                var start=reader.ReadUInt32();
                var size=reader.ReadUInt32();
                var original=reader.ReadUInt32();
                stream.Position+=6;
                var compression=reader.ReadByte();
                stream.Position+=5;
                if(start+(long)size>index || compression>1)throw new InvalidDataException();
                if(mod.Key!="Lobby")return;
                var next=stream.Position;
                stream.Position=start;
                using var data=new MemoryStream(reader.ReadBytes(checked((int)size)));
                using var decoded=new MemoryStream();
                if(compression==1)
                {
                    using var z=new ZLibStream(data,CompressionMode.Decompress);
                    z.CopyTo(decoded);
                }
                else data.CopyTo(decoded);
                if(decoded.Length!=original)throw new InvalidDataException();
                CheckLobby(name.ToLowerInvariant(),Encoding.Latin1.GetString(decoded.GetBuffer(),0,(int)decoded.Length));
                stream.Position=next;
            }
            Walk("",0);
            if(stream.Position!=stream.Length)throw new InvalidDataException("Incomplete file index.");
        }
        if(seen.Count==0 || mod.Key=="Lobby" && (!seen.Contains(Connection) || !seen.Contains("scripts/game/lobby/gc_missionclientpayload.c")))
            throw new InvalidDataException("Missing required release files.");
    }

    const string Connection="scripts/game/lobby/gc_missionserverconnection.c";
    static void CheckLobby(string name,string body)
    {
        if(Regex.IsMatch(body,"(?i)bearer\\s+[a-z0-9._~-]{16,}|(?:api[_-]?key|clientsecret|access_token)[\"']?\\s*[:=]\\s*[\"']?[^\\s\"']{8,}|-----BEGIN (?:RSA )?PRIVATE KEY-----"))
            throw new InvalidDataException("Possible credential in Lobby archive.");
        if(Path.GetExtension(name) is not (".c" or ".layout" or ".conf" or ".et"))return;
        const string connections="platform.OpenBrowser(\"https://new.globalconflicts.net/account.html#connections\");";
        if(name=="scripts/game/ui/gc_missionreviewpanel.c" && body.Contains(connections))
            body=body.Remove(body.IndexOf(connections,StringComparison.Ordinal),connections.Length);
        const string invite="platform.OpenBrowser(\"https://\" + GC_DISCORD_HOST + \"/\");";
        if(name=="scripts/game/player/gc_firstvisitcontroller.c" &&
           body.Contains("protected static const string GC_DISCORD_HOST = \"discord.globalconflicts.net\";") &&
           Regex.Count(body,"GC_DISCORD_HOST",RegexOptions.IgnoreCase)==3 && body.Contains(invite))
            body=body.Remove(body.IndexOf(invite,StringComparison.Ordinal),invite.Length);
        if(Regex.IsMatch(body,@"(?i)OpenBrowser|SCR_BrowserLinkComponent|allowLocalTest") ||
           name!=Connection && Regex.IsMatch(body,@"(?i)GetRestApi|SetHeaders\s*\("))throw new InvalidDataException("Unexpected Lobby web access.");
        if(name!=Connection)return;
        var guard=body.IndexOf("!Replication.IsServer() || RplSession.Mode() != RplMode.Dedicated",StringComparison.Ordinal);
        if(guard<0 || body.IndexOf("$profile:",StringComparison.Ordinal)<=guard || !body.Contains("url.StartsWith(\"https://\")"))
            throw new InvalidDataException("Missing dedicated HTTPS guard.");
    }
}
