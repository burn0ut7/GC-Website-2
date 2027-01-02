using System.Text.RegularExpressions;
using GC.Infrastructure;
using Npgsql;

namespace GC.Worker;

// Workbench logs can include credentials, account details and local paths. Only
// fixed labels and numeric response codes are suitable for the operator page.
internal static class WorkshopLog
{
    static readonly (string Pattern,string Label)[] Hints=[
        (@"asset processing took too long","Workshop processing timed out"),
        (@"bad request","bad request"),
        (@"\b(?:changelog|change ?notes?)\b","change notes"),
        (@"\b(?:title|summary|description|thumbnail|preview|tags)\b","listing details"),
        (@"\b(?:too long|length limit|maximum length|exceeds? (?:maximum|limit))\b","length limit"),
        (@"\b(?:version number|version mismatch|version .*?lower than|outdated version)\b","version number"),
        (@"\b(?:missing dependency|dependenc(?:ies|y) (?:invalid|missing|not found))\b","dependencies"),
        (@"\b(?:quota|storage limit|no space|disk full)\b","storage limit"),
        (@"\b(?:already processing|still being processed|upload pending)\b","processing"),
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
               !Regex.IsMatch(line,@"(?i)backend|publish|upload|restapi|authentication|checking add-?on processing") ||
               Regex.IsMatch(line,@"(?i)error|fail|denied|forbidden|\([EF]\)"))continue;
            var next=Regex.IsMatch(line,@"(?i)checking add-?on processing status|project uploaded successfully")?"Files sent. Waiting for Workshop processing.":
                Regex.IsMatch(line,@"(?i)(?:upload|publish).{0,80}(?:complete|success|succeeded)")?"Workbench reported completion":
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
        string? pendingLabel=null;
        while(lines.ReadLine() is {} line)
        {
            lineNumber++;
            if(WorkshopReply.ProcessingTimeout(line))
            {
                issues["Workshop processing timed out. Workshop requested another upload."]=lineNumber;
                continue;
            }
            if(!Regex.IsMatch(line,@"(?i)backend|workshop|upload|publish|restapi|http|curl"))continue;
            if(!Regex.IsMatch(line,@"(?i)\([EFW]\)|error|fail|denied|unauthori|forbidden|invalid|expired|not logged|timed[ _-]?out|timeout was reached|HTTP\S* [45]\d\d"))continue;
            var reply=WorkshopReply.Parse(line);
            if(reply!=null && reply.Code.Length>0)
            {
                if(reply.Pending)
                {
                    if(pendingLabel!=null)issues.Remove(pendingLabel);
                    pendingLabel=reply.Description;
                }
                issues[reply.Description]=lineNumber;
                continue;
            }
            var labels=new List<string>();
            var code=Regex.Match(line,@"(?i)\b(?:HTTP(?:/\d(?:\.\d)?)?|status(?: code)?|response(?: code)?|code)\s*[:=()]?\s*([45]\d\d)\b");
            if(code.Success)labels.Add("HTTP "+code.Groups[1].Value);
            var engine=Regex.Match(line,@"(?i)\b(?:code|error)\s*[:=]?\s*(0x[0-9a-f]{8})\b");
            if(engine.Success)labels.Add(engine.Groups[1].Value);
            foreach(var (pattern,label) in Hints)if(Regex.IsMatch(line,pattern,RegexOptions.IgnoreCase))labels.Add(label);
            if(!code.Success && Regex.IsMatch(line,@"\b(?:401|403|409|429|503|504)\b"))
                labels.Add("numeric "+Regex.Match(line,@"\b(?:401|403|409|429|503|504)\b").Value);
            var source=reply!=null?reply.Operation:Regex.IsMatch(line,@"(?i)publish|upload")?"Upload":Regex.IsMatch(line,@"(?i)workshop")?"Workshop":
                Regex.IsMatch(line,@"(?i)restapi|http|curl")?"Request":"Backend";
            if(labels.Count==0 && !Regex.IsMatch(line,@"(?i)\([EF]\)|error|fail"))continue;
            var entry=source+" "+(labels.Count>0?string.Join(", ",labels):"error");
            issues[entry]=lineNumber;
        }
        return string.Join(" · ",issues.OrderBy(i=>i.Value).TakeLast(6).Select(i=>"L"+i.Value+" "+i.Key));
    }

    internal static async Task Record(NpgsqlDataSource db,Guid id,int attempt,string log,CancellationToken ct,bool running=false,string previous="",DesktopPublisher.Job? job=null)
    {
        var summary=Summary(log);
        var stage=Stage(log);
        if(summary.Length==0)summary=stage;
        else if(stage.Length>0 && !summary.Contains("assetVersionUploadPending",StringComparison.Ordinal))summary+=" · "+stage;
        if(summary.Length==0 && running)summary=log.Length==0?"Waiting for the Workbench log.":"Workbench running. No upload progress reported yet.";
        if(summary.Length==0)summary=log.Length==0?"No console log available.":"No recognized upload error in the Workbench log.";
        if(previous.Length>0)summary+=" · Previous attempt "+previous;
        var decision=job==null?null:WorkshopUpload.Classify(1,log,false,job);
        if(decision!=null && summary.Contains("assetVersionUploadPending",StringComparison.Ordinal) &&
           decision.Outcome is WorkshopUpload.Outcome.Unknown or WorkshopUpload.Outcome.Submitted)
            summary+=" · "+decision.Detail;
        var mode=decision?.Outcome switch {
            WorkshopUpload.Outcome.Submitted=>"confirm",
            WorkshopUpload.Outcome.Rejected=>"blocked",
            WorkshopUpload.Outcome.Unknown=>"confirm",
            _=>""
        };
        await using var update=db.CreateCommand("""
            UPDATE gc.workshop_releases SET upload_evidence=$3,
                processing_until=coalesce(processing_until,
                    (CASE WHEN state='uploading' THEN now() ELSE updated_at END)+$4::interval),
                recovery_mode=CASE WHEN $5<>'' OR $6 THEN $5 ELSE recovery_mode END
            WHERE id=$1 AND upload_attempt=$2 AND (upload_evidence<>$3 OR processing_until IS NULL AND $4 IS NOT NULL OR recovery_mode<>$5)
            """);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(attempt);
        update.Parameters.AddWithValue(summary);
        update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Interval,(object?)decision?.PendingWindow??DBNull.Value);
        update.Parameters.AddWithValue(mode);
        update.Parameters.AddWithValue(decision?.PendingWindow!=null ||
            decision?.Detail.Contains("processing timed out",StringComparison.Ordinal)==true);
        await update.ExecuteNonQueryAsync(ct);
    }

    // Reconcile the last incomplete attempt after a publisher upgrade. Never
    // launch a process, change an outcome, or inspect an unrelated project.
    internal static async Task Recover(NpgsqlDataSource db,string root,CancellationToken ct)
    {
        static bool Safe(string path)=>!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        if(!Directory.Exists(root) || !Safe(root))return;
        await using var query=db.CreateCommand("""
            SELECT mod,id,revision,upload_attempt,version FROM gc.workshop_releases
            WHERE state IN ('verify','failed') AND upload_attempt>0 AND (build_directory IS NULL OR upload_evidence='' OR upload_evidence LIKE '%Upload access denied%'
                OR upload_evidence LIKE '%Upload HTTP 400%' OR (processing_until IS NULL AND upload_evidence LIKE '%assetVersionUploadPending%'))
              AND revision IS NOT NULL AND version IS NOT NULL AND updated_at>now()-interval '48 hours'
            ORDER BY updated_at DESC LIMIT 15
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
            var current="";
            var prior="";
            foreach(var folder in Directory.GetDirectories(parent))
            {
                if(!Guid.TryParseExact(Path.GetFileName(folder),"N",out var directory) || !Safe(folder))continue;
                var notes=new FileInfo(Path.Combine(folder,"changes.txt"));
                if(!notes.Exists || notes.Length>16384 || !Safe(notes.FullName) ||
                   !(await File.ReadAllTextAsync(notes.FullName,ct)).TrimEnd().EndsWith(marker,StringComparison.Ordinal))continue;
                var logs=Path.Combine(folder,"upload-"+attempt);
                if(Directory.Exists(logs) && Safe(logs))
                {
                    current=await Read(logs,ct);
                    var source=Path.Combine(folder,"addon");
                    var project=new FileInfo(Path.Combine(source,"addon.gproj"));
                    if(Directory.Exists(source) && Safe(source) && project.Exists && project.Length<131072 && Safe(project.FullName) &&
                        (await File.ReadAllTextAsync(project.FullName,ct)).Contains(mod.Id,StringComparison.OrdinalIgnoreCase))
                        await ReleaseQueue.RecordBuildDirectory(db,id,directory,ct);
                }
                if(attempt>1)
                {
                    var last=Path.Combine(folder,"upload-"+(attempt-1));
                    if(!Directory.Exists(last) || !Safe(last))continue;
                    var body=await Read(last,ct);
                    prior=Stage(body);
                    if(prior.Length==0)prior=Summary(body);
                }
                if(current.Length>0 && (attempt==1 || prior.Length>0))break;
            }
            if(current.Length==0)continue;
            var job=new DesktopPublisher.Job(id,mod,row.GetString(2),row.GetString(4),"",false,attempt);
            await Record(db,id,attempt,current,ct,previous:prior,job:job);
            // Old publishers guessed all 400s were metadata problems. Correct
            // only that description, leaving approvals, stops and state intact.
            if(!Summary(current).Contains("HTTP 400",StringComparison.Ordinal))continue;
            await using var explain=db.CreateCommand("""
                UPDATE gc.workshop_releases SET detail=$3 WHERE id=$1 AND upload_attempt=$2 AND state='failed'
                  AND detail='Workshop rejected the package or its metadata. Check the Workbench log.'
                """);
            explain.Parameters.AddWithValue(id);
            explain.Parameters.AddWithValue(attempt);
            explain.Parameters.AddWithValue(Summary(current).Contains("assetVersionUploadPending",StringComparison.Ordinal)
                ?"Workshop was still processing a previous upload. No further attempts are running."
                :"Workshop rejected this request (HTTP 400). Check the operation and error code below.");
            await explain.ExecuteNonQueryAsync(ct);
        }
    }
}
