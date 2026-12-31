using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using GC.Infrastructure;

namespace GC.Worker;

internal record WorkshopVersion(string Version, DateTimeOffset Created, string Notes)
{
    static readonly HttpClient Client = new(){Timeout=TimeSpan.FromSeconds(25)};

    public static async Task<WorkshopVersion> Read(WorkshopMod mod, CancellationToken ct)
    {
        var html=await Client.GetStringAsync($"https://reforger.armaplatform.com/workshop/{mod.Id}/changelog",ct);
        var data=Regex.Match(html,"<script id=\"__NEXT_DATA__\"[^>]*>(.*?)</script>",RegexOptions.Singleline);
        using var json=JsonDocument.Parse(data.Groups[1].Value);
        var page=json.RootElement.GetProperty("props").GetProperty("pageProps");
        if(page.GetProperty("asset").GetProperty("id").GetString()!=mod.Id) throw new InvalidDataException("Unexpected Workshop ID.");
        var row=page.GetProperty("changelogs").GetProperty("rows")[0];
        if(!row.GetProperty("approved").GetBoolean() || !row.GetProperty("published").GetBoolean()
           || row.GetProperty("processing").GetString()!="SUCCESS") throw new InvalidDataException("Workshop update still pending.");
        return new(row.GetProperty("version").GetString()!,row.GetProperty("createdAt").GetDateTimeOffset(),
                   row.GetProperty("changelog").GetString()??"");
    }
}

internal sealed class ReleaseSource(string directory)
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"GC Workshop");
    public static ReleaseSource For(WorkshopMod mod) => new(Path.Combine(Root,mod.Key+".git"));

    public async Task<string> Git(CancellationToken ct,params string[] args)
    {
        Directory.CreateDirectory(directory);
        var start=new ProcessStartInfo("git"){WorkingDirectory=directory,UseShellExecute=false,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=System.Text.Encoding.UTF8};
        start.Environment["GIT_TERMINAL_PROMPT"]="0";
        start.Environment.Remove("ConnectionStrings__Gc");
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var p=Process.Start(start)??throw new IOException("Git unavailable.");
        var output=p.StandardOutput.ReadToEndAsync(ct);
        var error=p.StandardError.ReadToEndAsync(ct);
        try {await p.WaitForExitAsync(ct);}
        catch(OperationCanceledException){if(!p.HasExited)p.Kill(true);throw;}
        if(p.ExitCode!=0)throw new IOException($"Git {args[0]} failed: {(await error).Trim()}");
        return (await output).TrimEnd('\r','\n');
    }

    public async Task<string> Fetch(WorkshopMod mod,CancellationToken ct)
    {
        if(!File.Exists(Path.Combine(directory,"HEAD")))await Git(ct,"init","--bare");
        await Git(ct,"fetch","--no-tags","--no-recurse-submodules",$"https://github.com/{mod.Repository}.git",
            $"+refs/heads/{mod.Branch}:refs/heads/{mod.Branch}");
        var sha=await Git(ct,"rev-parse","refs/heads/"+mod.Branch);
        if(!Regex.IsMatch(sha,"^[0-9a-f]{40}$"))throw new InvalidDataException();
        ValidateProject(await Git(ct,"show",sha+":addon.gproj"),mod);
        return sha;
    }

    public static void ValidateProject(string project,WorkshopMod mod)
    {
        if(Regex.Match(project,"(?m)^\\s*GUID\\s+\"([A-Fa-f0-9]+)\"").Groups[1].Value!=mod.Id)
            throw new InvalidDataException("The addon GUID does not match the registered Workshop item.");
    }

    record Mission(string Path,string World,string Title,string Author,string Players)
    {
        public string Display => Title+(Players.Length>0?$" ({Players} players)":"")+(Author.Length>0?$" by {Author}":"");
    }

    async Task<Dictionary<string,Mission>> Headers(string sha,CancellationToken ct)
    {
        var temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".zip");
        try
        {
            await Git(ct,"archive","--format=zip","--output="+temp,sha,"--","Missions");
            using var zip=ZipFile.OpenRead(temp);
            var result=new Dictionary<string,Mission>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in zip.Entries.Where(e=>e.FullName.EndsWith(".conf",StringComparison.OrdinalIgnoreCase)))
            {
                using var stream=new StreamReader(entry.Open());
                var body=await stream.ReadToEndAsync(ct);
                string Field(string key)=>Regex.Match(body,"(?im)^\\s*"+key+"\\s+\"([^\"]*)\"").Groups[1].Value.Trim();
                var world=Regex.Replace(Field("World"),@"^\{[^}]+\}","").Replace('\\','/');
                if(world.Length==0)continue;
                var title=Field("m_sName");
                var id=entry.FullName;
                if(zip.GetEntry(entry.FullName+".meta") is {} meta)
                {
                    using var reader=new StreamReader(meta.Open());
                    var guid=Regex.Match(await reader.ReadToEndAsync(ct),@"\{([0-9A-Fa-f]{16})\}");
                    if(guid.Success)id=guid.Groups[1].Value;
                }
                result.Add(id,new(entry.FullName,world,title.Length>0?title:Path.GetFileNameWithoutExtension(entry.FullName),
                    Field("m_sAuthor"),Regex.Match(body,@"(?m)^\s*m_iPlayerCount\s+(\d+)").Groups[1].Value));
            }
            return result;
        }
        finally {File.Delete(temp);}
    }

    public async Task<string> Notes(WorkshopMod mod,string before,string sha,CancellationToken ct)
    {
        var lines=new List<string>();
        if(mod.Key=="Missions" && before.Length>0)
        {
            var old=await Headers(before,ct);
            var now=await Headers(sha,ct);
            var changes=(await Git(ct,"diff","--name-only","--no-renames","-z",before,sha)).Split('\0',StringSplitOptions.RemoveEmptyEntries);
            bool Changed(Mission m)=>changes.Any(path=>path.Equals(m.Path,StringComparison.OrdinalIgnoreCase)
                ||path.StartsWith("Scripts/Game/"+Path.ChangeExtension(m.Path["Missions/".Length..],null)+"/",StringComparison.OrdinalIgnoreCase)
                ||path.Equals(m.Path+".meta",StringComparison.OrdinalIgnoreCase)
                ||path.Equals(m.World,StringComparison.OrdinalIgnoreCase)
                ||path.StartsWith(Path.ChangeExtension(m.World,null)+"_Layers/",StringComparison.OrdinalIgnoreCase)
                ||path.StartsWith(m.World+"_Layers/",StringComparison.OrdinalIgnoreCase));
            foreach(var (id,m) in now.Where(x=>!old.ContainsKey(x.Key)))lines.Add("Added: "+m.Display);
            foreach(var (id,m) in old.Where(x=>!now.ContainsKey(x.Key)))lines.Add("Removed: "+m.Title);
            foreach(var (id,m) in now)
                if(old.TryGetValue(id,out var prior) && (m!=prior||Changed(m)))
                    lines.Add("Updated: "+(prior.Title==m.Title?"":prior.Title+" → ")+m.Title);
        }
        var subjects=await Git(ct,"log","--no-merges","--format=%s","-40",before.Length==0?sha:before+".."+sha);
        var details=subjects.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Where(s=>!Regex.IsMatch(s,@"^(updates?|fix(es)?|wip|merge\b.*|[.]+)$",RegexOptions.IgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        if(lines.Count==0)lines.AddRange(details.Select(s=>"• "+s));
        if(lines.Count==0)lines.Add($"GC {mod.Key} content update");
        var notes=string.Join("\n",lines);
        return notes.Length<=1800?notes:notes[..(notes.LastIndexOf('\n',1760) is >0 and var cut ? cut : 1760)]+"\n… See GitHub for the full list.";
    }
}
