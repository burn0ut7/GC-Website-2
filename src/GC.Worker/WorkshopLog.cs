using System.Text.RegularExpressions;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

// Workbench logs can include credentials, account details and local paths. Only
// fixed labels and numeric response codes are suitable for the operator page.
internal static class WorkshopLog
{
    static readonly (string Pattern,string Label)[] Hints=[
        (@"not a contributor|contributor permission|not (?:an? )?owner","contributor or owner"),
        (@"not logged in|unauthenticated|authenticat\w* (?:fail|error)|unauthori[zs]ed","authentication"),
        (@"expired|invalid token|invalid session|token invalid","invalid or expired session"),
        (@"already logged|other session|concurrent|another instance|duplicate session","session conflict"),
        (@"forbidden","forbidden"),(@"(?:permission|access) denied","access denied"),
        (@"\b(?:cannot open|failed to open|cannot write|sharing violation|file system|filesystem|file access|read.only file)\b","file access"),
        (@"\b(?:authori[sz]ation|ownership|contributor|owner rights)\b","account permissions"),
        (@"\b(?:not licensed|license missing|license required)\b","license"),
        (@"not allowed|not permitted|insufficient permission","permission restriction"),
        (@"timed[ _-]?out|timeout (?:was reached|expired|occurred)|curl(?: error)?[ :]+28\b","timeout"),
        (@"rate limit|too many requests","rate limit"),
        (@"validation failed|invalid (?:metadata|addon|package)","validation"),
        (@"already exists|version (?:already|conflict)","version conflict"),
        (@"connection (?:reset|lost|refused)|could not resolve","connection failure"),
        (@"(?:publish|upload).{0,50}(?:error|fail|reject)","upload failed")
    ];

    // A killed Workbench can leave its console file locked for a moment.
    // Diagnostics must never replace a timeout with an unknown transfer result.
    internal static async Task<string> Read(string directory,CancellationToken ct)
    {
        for(var i=0;i<4;i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var files=Directory.GetFiles(directory,"console.log",new EnumerationOptions {
                    RecurseSubdirectories=true,MaxRecursionDepth=2,AttributesToSkip=FileAttributes.ReparsePoint
                });
                if(files.Length>1)return "";
                if(files.Length==1)
                {
                    await using var stream=new FileStream(files[0],FileMode.Open,FileAccess.Read,
                        FileShare.ReadWrite|FileShare.Delete,65536,FileOptions.Asynchronous);
                    if(stream.Length>32*1024*1024)stream.Seek(-32*1024*1024,SeekOrigin.End);
                    using var reader=new StreamReader(stream);
                    return await reader.ReadToEndAsync(ct);
                }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Workbench log unavailable ({e.GetType().Name}, {e.HResult & 0xffff}).");
            }
            if(i<3)await Task.Delay(150<<i,ct);
        }
        return "";
    }

    // Only allowlisted stages leave the server. An upload command line or a
    // staging path alone says nothing about how far the transfer progressed.
    internal static string Stage(string log)
    {
        using var lines=new StringReader(log);
        var stage="";
        var number=0;
        var at=0;
        while(lines.ReadLine() is {} line)
        {
            number++;
            if(line.Length>4096 || line.Contains("-publishAddon",StringComparison.OrdinalIgnoreCase) ||
               !Regex.IsMatch(line,@"(?i)backend|publish|upload|restapi|authentication") ||
               Regex.IsMatch(line,@"(?i)error|fail|denied|forbidden|\([EF]\)"))continue;
            var next=Regex.IsMatch(line,@"(?i)(?:upload|publish).{0,80}(?:complete|success|succeeded)")?"Workbench reported completion":
                Regex.IsMatch(line,@"(?i)(?:upload|publish).{0,80}(?:pending|waiting|processing)")?"Waiting for Workshop":
                Regex.IsMatch(line,@"(?i)\buploading\b|\bupload (?:started|progress)\b|\bstarting (?:the )?upload\b")?"Upload started":
                Regex.IsMatch(line,@"(?i)\bpublishing\b|\bpublish (?:request|started|addon|add-on)\b")?"Publishing started":
                Regex.IsMatch(line,@"(?i)\b(?:logged in|authenticated|login successful|authentication successful)\b")?"Signed in":
                Regex.IsMatch(line,@"(?i)\b(?:logging in|authenticating|login request)\b")?"Signing in":"";
            if(next.Length>0){stage=next;at=number;}
        }
        return stage.Length==0?"":$"L{at} {stage}";
    }

    internal static string Summary(string log)
    {
        using var lines=new StringReader(log);
        var issues=new Dictionary<string,int>();
        int lineNumber=0;
        while(lines.ReadLine() is {} line)
        {
            lineNumber++;
            if(!Regex.IsMatch(line,@"(?i)backend|workshop|upload|publish|restapi|http|curl"))continue;
            if(!Regex.IsMatch(line,@"(?i)\([EFW]\)|error|fail|denied|unauthori|forbidden|invalid|expired|not logged|timed[ _-]?out|timeout was reached|HTTP\S* [45]\d\d"))continue;
            var labels=new List<string>();
            var code=Regex.Match(line,@"(?i)\b(?:HTTP(?:/\d(?:\.\d)?)?|status(?: code)?|response(?: code)?|code)\s*[:=()]?\s*([45]\d\d)\b");
            if(code.Success)labels.Add("HTTP "+code.Groups[1].Value);
            var engine=Regex.Match(line,@"(?i)\b(?:code|error)\s*[:=]?\s*(0x[0-9a-f]{8})\b");
            if(engine.Success)labels.Add(engine.Groups[1].Value);
            foreach(var (pattern,label) in Hints)if(Regex.IsMatch(line,pattern,RegexOptions.IgnoreCase))labels.Add(label);
            if(!code.Success && Regex.IsMatch(line,@"\b(?:401|403|409|429|503|504)\b"))
                labels.Add("numeric "+Regex.Match(line,@"\b(?:401|403|409|429|503|504)\b").Value);
            var source=Regex.IsMatch(line,@"(?i)publish|upload")?"Upload":Regex.IsMatch(line,@"(?i)workshop")?"Workshop":
                Regex.IsMatch(line,@"(?i)restapi|http|curl")?"Request":"Backend";
            if(labels.Count==0 && !Regex.IsMatch(line,@"(?i)\([EF]\)|error|fail"))continue;
            var entry=source+" "+(labels.Count>0?string.Join(", ",labels):"error");
            issues[entry]=lineNumber;
        }
        return string.Join(" · ",issues.OrderBy(i=>i.Value).TakeLast(6).Select(i=>"L"+i.Value+" "+i.Key));
    }

    internal static async Task Record(NpgsqlDataSource db,Guid id,int attempt,string log,CancellationToken ct,bool running=false)
    {
        var summary=Summary(log);
        if(summary.Length==0)summary=Stage(log);
        if(summary.Length==0 && running)summary=log.Length==0?"Waiting for the Workbench log.":"Workbench running. No upload progress reported yet.";
        if(summary.Length==0)summary=log.Length==0?"No console log available.":"No recognized upload error in the Workbench log.";
        await using var update=db.CreateCommand("""
            UPDATE gc.workshop_releases SET upload_evidence=$3 WHERE id=$1 AND upload_attempt=$2 AND upload_evidence<>$3
            """);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(attempt);
        update.Parameters.AddWithValue(summary);
        await update.ExecuteNonQueryAsync(ct);
    }

    // Reconcile the last incomplete attempt after a publisher upgrade. Never
    // launch a process, change an outcome, or inspect an unrelated project.
    internal static async Task Recover(NpgsqlDataSource db,string root,CancellationToken ct)
    {
        static bool Safe(string path)=>!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        if(!Directory.Exists(root) || !Safe(root))return;
        await using var query=db.CreateCommand("""
            SELECT DISTINCT ON (mod) mod,id,revision,upload_attempt FROM gc.workshop_releases
            WHERE state IN ('verify','failed') AND upload_attempt>0 AND (upload_evidence='' OR upload_evidence LIKE '%Upload access denied')
              AND revision IS NOT NULL AND updated_at>now()-interval '48 hours'
            ORDER BY mod,updated_at DESC
            """);
        await using var row=await query.ExecuteReaderAsync(ct);
        while(await row.ReadAsync(ct))
        {
            var mod=WorkshopMod.All.Single(m=>m.Key==row.GetString(0));
            var id=row.GetGuid(1);
            var marker=ReleaseQueue.Marker(id,row.GetString(2));
            var attempt=row.GetInt32(3);
            var parent=Path.Combine(root,mod.Key);
            if(!Directory.Exists(parent) || !Safe(parent))continue;
            foreach(var folder in Directory.GetDirectories(parent))
            {
                if(!Guid.TryParseExact(Path.GetFileName(folder),"N",out _) || !Safe(folder))continue;
                var notes=new FileInfo(Path.Combine(folder,"changes.txt"));
                if(!notes.Exists || notes.Length>16384 || !Safe(notes.FullName) ||
                   !(await File.ReadAllTextAsync(notes.FullName,ct)).TrimEnd().EndsWith(marker,StringComparison.Ordinal))continue;
                var logs=Path.Combine(folder,"upload-"+attempt);
                if(!Directory.Exists(logs) || !Safe(logs))continue;
                var files=Directory.GetFiles(logs,"console.log",new EnumerationOptions {
                    RecurseSubdirectories=true,MaxRecursionDepth=2,AttributesToSkip=FileAttributes.ReparsePoint
                });
                if(files.Length!=1 || new FileInfo(files[0]).Length>32*1024*1024)continue;
                var body=await Read(logs,ct);
                if(body.Length>0)await Record(db,id,attempt,body,ct);
                break;
            }
        }
    }
}
