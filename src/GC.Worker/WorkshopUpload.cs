using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace GC.Worker;

// The same release id, version and package are reused on every attempt.
// An unavailable changelog is never evidence that the last upload failed.
internal static class WorkshopUpload
{
    internal enum Outcome { Submitted, Retry, Rejected, Unknown, Deferred }
    internal record Attempt(Outcome Outcome,string Detail,TimeSpan? PendingWindow=null);
    internal record Result(string State,string Detail,WorkshopVersion? Live=null);
    internal record Progress(int Attempt,string Detail,TimeSpan? Wait=null,string Phase="checking");

    // The desktop publisher already holds the exclusive database lease for this host.
    // One linked Bohemia account has one Workbench transfer slot. Confirmation and
    // cooldowns release the slot so the next approved mod gets a turn.
    static readonly SemaphoreSlim UploadSlot=new(1,1);

    internal static string NextVersion(string current)
    {
        if(!Regex.IsMatch(current,@"\A[0-9]+(?:\.[0-9]+){2,3}\z"))
            throw new InvalidDataException("Unexpected Workshop version.");
        var split=current.LastIndexOf('.')+1;
        return current[..split]+checked(int.Parse(current[split..],CultureInfo.InvariantCulture)+1).ToString(CultureInfo.InvariantCulture);
    }

    // Only allowlisted diagnoses leave the operator desktop. Workbench can log tokens and paths.
    internal static Attempt Classify(int exitCode,string log,bool timedOut,DesktopPublisher.Job? job=null)
    {
        var reason="";
        var transient="";
        var submitted=false;
        var processingExpired=false;
        var transferLine=0;
        var lineNumber=0;
        WorkshopReply? pending=null;
        var cleanup=false;
        var mismatch="";
        using var reader=new StringReader(log);
        while(reader.ReadLine() is {} line)
        {
            lineNumber++;
            // A completed transfer is not the same as a processed release.
            // A later explicit backend timeout supersedes the transfer result.
            if(WorkshopReply.ProcessingTimeout(line))
            {
                submitted=false;
                processingExpired=true;
                continue;
            }
            if(Regex.IsMatch(line,@"(?i)\bchecking add-?on processing status\b"))
            {
                if(pending==null){submitted=true;transferLine=lineNumber;}
                continue;
            }
            if(!Regex.IsMatch(line,@"(?i)publish|upload|workshop|backend|restapi|http"))continue;
            var reply=WorkshopReply.Parse(line);
            if(reply?.Pending==true)
            {
                // CreateAssetUpload was refused while an earlier request was
                // processing. Only a timed hold for this exact mod and version
                // can be retried after its expiry. Never increment around it.
                if(job==null)mismatch="No approved release to compare.";
                else if(reply.Asset.Length>0 && !job.Mod.Id.Equals(reply.Asset,StringComparison.OrdinalIgnoreCase))
                    mismatch="Workshop named a different asset.";
                else if(reply.Version.Length>0 && reply.Version!=NextVersion(job.Version))
                    mismatch="Workshop named a different version.";
                // The backend response is newer than any earlier file transfer
                // or progress banner. A later real upload receipt still wins.
                submitted=false;
                pending=reply;
                continue;
            }
            if(reply?.Cleanup==true){cleanup=true;continue;}
            // Backend initialisation, permission and project-loading successes
            // can contain "upload" in a directory or operation name.
            if(Regex.IsMatch(line,@"(?i)\b(?:(?:project|add-?on|mod|asset) (?:was )?(?:uploaded|published) successfully|(?:publish(?:ing)?|upload(?:ing)?) (?:was )?(?:successful|succeeded|completed successfully)|successfully (?:published|uploaded))\b"))
                {submitted=true;transferLine=lineNumber;}
            if(!Regex.IsMatch(line,@"(?i)\([EF]\)|error|fail|reject|denied|forbidden|unauthori|invalid|timed[ _-]?out|timeout|not logged in|rate limit|connection (?:lost|reset|refused)|could not resolve host|temporarily unavailable|HTTP\S*\s+[45]\d\d"))continue;
            if(Regex.IsMatch(line,@"(?i)unauthori|not logged in|authentication failed|invalid token|\b401\b"))
                reason="Sign in to the linked Bohemia account in Workbench.";
            else if(Regex.IsMatch(line,@"(?i)forbidden|permission denied|access denied|not a contributor|not (?:the |an? )?owner|\b403\b"))
                reason="Access denied. Check the linked account and contributor permissions for this mod.";
            else if(Regex.IsMatch(line,@"(?i)version (?:already|conflict)|already exists|\b409\b"))
                reason="Workshop reported a version conflict. Check the live release before publishing again.";
            else if(Regex.IsMatch(line,@"(?i)too large|\b413\b"))
                reason="Workshop rejected the package size. Check the upload limit.";
            else if(Regex.IsMatch(line,@"(?i)invalid (?:package|addon|version|metadata)|validation failed|\b422\b"))
                reason="Workshop rejected the package or its metadata. Check the Workbench log.";
            else if(Regex.IsMatch(line,@"(?i)\b400\b") && reason.Length==0)
                reason="Workshop rejected the request (HTTP 400). Check the operation and error code before retrying.";
            else if(Regex.IsMatch(line,@"(?i)\b429\b|rate limit"))
                transient="Workshop rate limit reached.";
            else if(Regex.IsMatch(line,@"(?i)timed[ _-]?out|\btimeout (?:was reached|expired|occurred)\b|curl(?: error)?[ :]+28\b|(?:error|failed|request|operation|connection|curl|upload|publish).{0,50}\btimeout\b(?![=:])|\b(?:408|504)\b"))
                transient="Workshop request timed out.";
            else if(Regex.IsMatch(line,@"(?i)connection (?:lost|reset|refused)|could not resolve host|temporarily unavailable|\b(?:500|502|503)\b"))
                transient="Workshop connection or service temporarily unavailable.";
            else if(Regex.IsMatch(line,@"(?i)(?:publish|upload).{0,60}(?:failed|error|rejected)"))
                transient=transient.Length>0?transient:"Unclassified";
        }
        if(reason.Length>0)return new(Outcome.Rejected,reason);
        if(submitted)return new(Outcome.Submitted,$"Workbench reported a transfer at L{transferLine}. Waiting for Workshop confirmation.");
        if(pending!=null)
        {
            if(mismatch.Length>0)return new(Outcome.Unknown,mismatch+" Check the pending upload.");
            if(pending.Asset.Length==0 || pending.Version.Length==0)
                return new(Outcome.Unknown,"Workshop did not identify the pending asset and version.");
            if(pending.Minutes is not int minutes)
                return new(Outcome.Unknown,"Workshop did not provide a processing deadline.");
            return new(Outcome.Retry,"Workshop is still processing v"+pending.Version+".",TimeSpan.FromMinutes(minutes+1));
        }
        if(processingExpired)return new(Outcome.Retry,"Workshop processing timed out and requested another upload.");
        if(transient.Length>0 && transient!="Unclassified")return new(Outcome.Retry,transient);
        if(cleanup)return new(Outcome.Unknown,"Workshop could not confirm the cancelled upload. Recheck the release.");
        if(timedOut)return new(Outcome.Retry,"Workbench exceeded the upload time limit.");
        if(exitCode!=0 || transient=="Unclassified")
            return new(Outcome.Retry,$"Workbench stopped before confirming the upload (exit {exitCode}). It will relaunch after the Workshop check.");
        return new(Outcome.Submitted,"Workbench exited. Checking Workshop.");
    }

    internal static bool Temporary(Exception e)=>e is TimeoutException or OperationCanceledException ||
        e is HttpRequestException http && http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    internal static async Task<Result> Run(DesktopPublisher.Job job,
        Func<CancellationToken,Task<WorkshopVersion>> read,
        Func<int,CancellationToken,Task<Attempt>> send,
        Func<Progress,Task> report,Func<Task<bool>> stopped,
        Func<TimeSpan,CancellationToken,Task> delay,CancellationToken ct)
    {
        var marker=ReleaseQueue.Marker(job.Id,job.Sha);
        var target=NextVersion(job.Version);
        int attempts=job.PreviousAttempts,checks=0,misses=0;
        Attempt? last=attempts==0?null:job.ConfirmOnly
            ?new(Outcome.Submitted,"Checking the completed transfer.")
            :new(Outcome.Retry,job.PendingFor>TimeSpan.Zero?"Workshop is processing v"+target+".":"Recovering the last upload.");
        var accepted=job.ConfirmOnly;
        var remaining=job.PendingFor;
        var ownsSlot=false;
        void ReleaseSlot()
        {
            if(!ownsSlot)return;
            ownsSlot=false;
            UploadSlot.Release();
        }
        async Task<bool> Wait(string detail,TimeSpan duration)
        {
            ReleaseSlot();
            await report(new(attempts,detail,duration,"waiting"));
            while(duration>TimeSpan.Zero)
            {
                if(await stopped())return false;
                var slice=TimeSpan.FromSeconds(Math.Min(5,duration.TotalSeconds));
                await delay(slice,ct);
                duration-=slice;
            }
            return true;
        }
        Result Stop()=>attempts==0?new("cancelled","Stopped before uploading."):
            new("verify","Further attempts stopped. Recheck Workshop for the last upload.");
        try
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                if(last==null || last.Outcome==Outcome.Retry && !accepted && checks>0)
                {
                    var next=attempts==0?"Ready. Waiting for the upload slot.":"Retry ready. Waiting for the upload slot.";
                    var turn=UploadSlot.WaitAsync(ct);
                    if(!turn.IsCompletedSuccessfully)
                    {
                        // If reporting fails we still have to release the acquired slot.
                        try {await report(new(attempts,next,Phase:"queued"));}
                        finally {await turn;ownsSlot=true;}
                    }
                    else ownsSlot=true;
                    if(await stopped())return Stop();
                    await report(new(attempts,"Checking the current Workshop version before sending.",Phase:"checking"));
                }
                WorkshopVersion live;
                try
                {
                    live=await read(ct);
                    misses=0;
                }
                catch(Exception) when(!ct.IsCancellationRequested && last?.Outcome is Outcome.Rejected or Outcome.Unknown)
                {
                    return new(last.Outcome==Outcome.Rejected?"failed":"verify",last.Detail);
                }
                catch(Exception error) when(!ct.IsCancellationRequested && (Temporary(error)||error is WorkshopPending))
                {
                    // A pending release may already be the requested update. Never resubmit it.
                    var pending=error is WorkshopPending;
                    if(pending && attempts>0)accepted=true;
                    // A service outage can outlast an upload window. Keep checking while the
                    // attempt is retryable, without ever treating a failed read as permission to send.
                    misses++;
                    var seconds=error is HttpRequestException {StatusCode: HttpStatusCode.TooManyRequests}?300:
                        pending?(misses>=60?120:30):Math.Min(300,30*(1<<Math.Min(4,misses-1)));
                    var reason=pending?"Workshop is processing a release.":"Workshop status unavailable. Uploads paused.";
                    if(!await Wait(reason+$" Checking again in {seconds} seconds.",TimeSpan.FromSeconds(seconds)))return Stop();
                    continue;
                }
                if(live.Version!=job.Version)
                {
                    if(live.Notes.Contains(marker,StringComparison.Ordinal))
                        return new("published",$"Workshop confirmed v{live.Version}.",live);
                    return new(attempts>0?"verify":"failed","Workshop changed to v"+live.Version+" without this release reference. Review the new version.");
                }
                if(last!=null)
                {
                    if(last.Outcome is Outcome.Rejected or Outcome.Unknown)
                        return new(last.Outcome==Outcome.Rejected?"failed":"verify",last.Detail);
                    if(await stopped())return Stop();
                    if(accepted || last.Outcome==Outcome.Submitted)
                    {
                        var interval=++checks>=60?120:30;
                        if(!await Wait($"Waiting for Workshop to confirm v{target}. Checking again in {interval} seconds.",TimeSpan.FromSeconds(interval)))return Stop();
                        continue;
                    }
                    if(remaining>TimeSpan.Zero)
                    {
                        // The backend gave a processing deadline. Release the sender
                        // and keep checking for asynchronous success during the hold.
                        var pause=remaining>TimeSpan.FromMinutes(1)?TimeSpan.FromMinutes(1):remaining;
                        var message=last.Detail+" Rechecking before another attempt in "+(int)Math.Ceiling(remaining.TotalMinutes)+" min.";
                        if(!await Wait(message,pause))return Stop();
                        remaining-=pause;
                        if(remaining<=TimeSpan.Zero)checks=1;
                        continue;
                    }
                    if(checks++==0)
                    {
                        // A full Lobby pass already backed off and rebuilt. Check twice
                        // with a short gap, and keep the exclusive slot free between reads.
                        var seconds=job.FullCycle?5:last.Detail.Contains("rate limit")?300:Math.Min(300,60*(1<<Math.Min(3,attempts-1)));
                        if(!await Wait(last.Detail+" Checking Workshop before attempt "+(attempts+1)+".",TimeSpan.FromSeconds(seconds)))return Stop();
                        continue;
                    }
                }
                if(await stopped())return Stop();
                checks=0;
                attempts++;
                await report(new(attempts,$"Attempt {attempts} · uploading v{target} to Workshop."));
                if(!ownsSlot)throw new InvalidOperationException("No upload slot reserved.");
                var outcome=await send(attempts,ct);
                if(outcome.Outcome==Outcome.Deferred)
                {
                    // No process was started. Keep the next attempt number and
                    // require another fresh Workshop check when the slot returns.
                    attempts--;
                    checks=1;
                    if(!await Wait(outcome.Detail+" Checking again in one minute.",TimeSpan.FromMinutes(1)))return Stop();
                    continue;
                }
                last=outcome;
                remaining=last.PendingWindow??TimeSpan.Zero;
                ReleaseSlot();
                await report(new(attempts,last.Detail+" Checking the release reference."));
            }
        }
        finally {ReleaseSlot();}
    }
}

internal sealed class WorkshopPending():Exception("Workshop update still pending.");
