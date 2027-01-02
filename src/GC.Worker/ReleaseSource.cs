using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using GC.Infrastructure;

namespace GC.Worker;

internal record WorkshopVersion(string Version, DateTimeOffset Created, string Notes)
{
    static readonly HttpClient Client = new(){Timeout=TimeSpan.FromSeconds(25)};

    public static Task<WorkshopVersion> Read(WorkshopMod mod,CancellationToken ct)=>Read(Client,mod,ct);

    internal static async Task<WorkshopVersion> Read(HttpClient client,WorkshopMod mod,CancellationToken ct)
    {
        // The public CDN can serve yesterday's changelog even with Cache-Control: no-cache.
        // A per-read URL is essential when looking for a just-submitted release.
        using var request=new HttpRequestMessage(HttpMethod.Get,
            $"https://reforger.armaplatform.com/workshop/{mod.Id}/changelog?gc_check={Guid.NewGuid():N}");
        request.Headers.CacheControl=new(){NoCache=true,NoStore=true};
        using var response=await client.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        if(response.Headers.Age>TimeSpan.FromSeconds(30))
            throw new HttpRequestException("Workshop returned a stale release history.",null,System.Net.HttpStatusCode.ServiceUnavailable);
        var html=await response.Content.ReadAsStringAsync(ct);
        var data=Regex.Match(html,"<script id=\"__NEXT_DATA__\"[^>]*>(.*?)</script>",RegexOptions.Singleline);
        using var json=JsonDocument.Parse(data.Groups[1].Value);
        var page=json.RootElement.GetProperty("props").GetProperty("pageProps");
        var asset=page.GetProperty("asset");
        if(asset.GetProperty("id").GetString()!=mod.Id)throw new InvalidDataException("Unexpected Workshop ID.");
        var row=page.GetProperty("changelogs").GetProperty("rows")[0];
        var version=row.GetProperty("version").GetString()!;
        if(!row.GetProperty("approved").GetBoolean() || !row.GetProperty("published").GetBoolean()
           || row.GetProperty("processing").GetString()!="SUCCESS"
           || version!=asset.GetProperty("currentVersionNumber").GetString()
           || row.GetProperty("id").ToString()!=asset.GetProperty("currentVersionId").ToString())
            throw new WorkshopPending();
        return new(version,row.GetProperty("createdAt").GetDateTimeOffset(),row.GetProperty("changelog").GetString()??"");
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

    record Mission(string Path,string World,string Title,string Author,string Players,string Content)
    {
        public string Display => Title+(Players.Length>0?$" ({Players} players)":"")+(Author.Length>0?$" by {Author}":"");
    }

    async Task<Dictionary<string,Mission>> Headers(string sha,CancellationToken ct)
    {
        var temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".zip");
        try
        {
            if((await Git(ct,"ls-tree","--name-only",sha,"--","Missions")).Length==0)
                return new(StringComparer.OrdinalIgnoreCase);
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
                    Field("m_sAuthor"),Regex.Match(body,@"(?m)^\s*m_iPlayerCount\s+(\d+)").Groups[1].Value,
                    Regex.Replace(body.ReplaceLineEndings("\n"),@"(?m)^[ \t]*m_aRuntimeAddonIds\s*\{[^{}]*\}[ \t]*\n?","")));
            }
            return result;
        }
        finally {File.Delete(temp);}
    }

    public async Task<string> Notes(WorkshopMod mod,string before,string sha,CancellationToken ct)
    {
        var url=$"https://github.com/{mod.Repository}/";
        if(before.Length==0 || before==sha)
            return $"GC {mod.Key} update\n\nSource: {url}commit/{sha}";
        var link=$"Full changes: {url}compare/{before}...{sha}";
        if(mod.Key=="Missions")
        {
            var old=await Headers(before,ct);
            var now=await Headers(sha,ct);
            var changes=(await Git(ct,"diff","--name-only","--no-renames","-z",before,sha)).Split('\0',StringSplitOptions.RemoveEmptyEntries);
            bool RelatedChange(Mission m)=>changes.Any(path=>path.StartsWith("Scripts/Game/"+Path.ChangeExtension(m.Path["Missions/".Length..],null)+"/",StringComparison.OrdinalIgnoreCase)
                ||path.Equals(m.Path+".meta",StringComparison.OrdinalIgnoreCase)
                ||path.Equals(m.World,StringComparison.OrdinalIgnoreCase)
                ||path.Equals(m.World+".meta",StringComparison.OrdinalIgnoreCase)
                ||path.StartsWith(Path.ChangeExtension(m.World,null)+"/",StringComparison.OrdinalIgnoreCase)
                ||path.StartsWith(Path.ChangeExtension(m.World,null)+"_Layers/",StringComparison.OrdinalIgnoreCase)
                ||path.StartsWith(m.World+"_Layers/",StringComparison.OrdinalIgnoreCase));
            var added=new List<string>();
            var updated=new List<string>();
            var removed=new List<string>();
            var dependencies=0;
            foreach(var (id,m) in now)
            {
                if(!old.TryGetValue(id,out var prior))added.Add(m.Display);
                else if(m!=prior || RelatedChange(m))
                    updated.Add((prior.Title==m.Title?"":prior.Title+" → ")+m.Title);
                else if(changes.Contains(m.Path,StringComparer.OrdinalIgnoreCase))dependencies++;
            }
            foreach(var (id,m) in old)
                if(!now.ContainsKey(id))removed.Add(m.Title);
            if(added.Count+updated.Count+removed.Count+dependencies>0)
                return MissionNotes(added,updated,removed,link,dependencies);
        }
        var subjects=await Git(ct,["log","--no-merges","--format=%s","-100",before+".."+sha,"--",..ReleasePackage.LogPaths(mod)]);
        var highlights=subjects.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Where(s=>s.Length is >=6 and <=120 &&
                !Regex.IsMatch(s,@"^(updates?|fix(es)?|wip|merge\b.*|revert\b.*|(?:create|delete|update) \S+\.\w+)[. !]*$|https?://|[\p{C}]|(?:password|token|secret)\s*[:=]",RegexOptions.IgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
        var heading=mod.Key=="Missions"?"Shared mission content":$"GC {mod.Key}";
        return (highlights.Length==0?heading+" update":heading+" highlights\n• "+string.Join("\n• ",highlights))+"\n\n"+link;
    }

    internal static string MissionNotes(List<string> added,List<string> updated,List<string> removed,string link,int dependencies=0)
    {
        // Share the Workshop note budget across sections before filling unused space.
        var groups=new[]{added,updated,removed};
        var titles=new[]{"Added missions","Updated missions","Removed missions"};
        foreach(var group in groups)group.Sort(StringComparer.OrdinalIgnoreCase);
        var shown=new int[3];
        string Section(int i)
        {
            var list=groups[i];
            var rest=list.Count-shown[i];
            var suffix=rest==0?"":$"\n… and {rest} more";
            var shared=i==1?dependencies:0;
            var count=list.Count+shared;
            return $"{titles[i]} ({count})"+(count==0?"\nNone":"")+
                string.Concat(list.Take(shown[i]).Select(name=>"\n• "+name))+suffix+
                (shared==0?"":$"\n• Addon dependencies only ({shared})");
        }
        string Render()=>string.Join("\n\n",Enumerable.Range(0,3).Select(Section))+"\n\n"+link;
        bool grew;
        do
        {
            grew=false;
            for(var i=0;i<3;i++)
            {
                if(shown[i]>=groups[i].Count)continue;
                shown[i]++;
                if(Render().Length>1800)shown[i]--;
                else grew=true;
            }
        }while(grew);
        return Render();
    }
}
