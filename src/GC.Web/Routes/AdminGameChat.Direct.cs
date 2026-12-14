using System.Text.RegularExpressions;
using GC.Infrastructure;

namespace GC.Web;

internal sealed partial class AdminGameChat
{
    internal sealed record Receipt(string Id,string Status);
    sealed class Attempt(Guid sessionId,DateTime sent)
    {
        public Guid Session => sessionId;
        public DateTime Sent => sent;
        public bool Offered;
        public readonly TaskCompletionSource<string> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    readonly Dictionary<string,Attempt> attempts=new();
    bool capable;
    const string Unavailable="Your private Admin message could not be sent. Check that the server and player are online and try again.";
    const string Invalid="Use a Discord user mention or @ followed by an exact game name and a message. Put names with spaces in double quotes to disambiguate.";

    internal static bool IsAddressed(string content)
    {
        var start=Regex.Replace(content,@"^[\s\p{Cc}\p{Cf}]+","");
        return start.StartsWith('@') || start.StartsWith("<@",StringComparison.Ordinal);
    }

    internal async Task Direct(ulong id,ulong room,DateTime sent,ulong actor,string name,string raw,
        IReadOnlyCollection<ulong> mentions,Func<ulong,CancellationToken,Task<string?>> linked,
        Func<string,Task> notify,CancellationToken ct)
    {
        Guid current;
        lock(sync)
        {
            if(id<=newest) return;
            newest=id;
            current=capable && DateTime.UtcNow-seen<=TimeSpan.FromSeconds(10) ? session : Guid.Empty;
        }
        if(current==Guid.Empty) { await NotifyPrivate(notify,Unavailable); return; }

        var content=raw.Trim();
        var match=Regex.Match(content,@"^<@!?([0-9]{1,20})>\s+(.+)$",RegexOptions.Singleline);
        string text,target;
        if(match.Success && ulong.TryParse(match.Groups[1].Value,out var discord) && discord!=0 && mentions.Contains(discord))
        {
            text=GameChat.Clean(match.Groups[2].Value,500);
            if(text.Length==0) { await NotifyPrivate(notify,Invalid); return; }
            string? steam;
            try
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                steam=await linked(discord,deadline.Token);
            }
            catch(Exception e) when(!ct.IsCancellationRequested)
            {
                logger.LogWarning("Admin target lookup failed ({Reason})",e.GetType().Name);
                await NotifyPrivate(notify,Unavailable);
                return;
            }
            if(!SteamAccounts.ValidId(steam))
            {
                await NotifyPrivate(notify,"That Discord account has no unique linked Steam account. Your message was not sent.");
                return;
            }
            target="steam:"+steam;
        }
        else
        {
            // Lobby alone knows the current names. Never normalize, truncate or guess the recipient.
            text=content.StartsWith('@') ? content[1..].TrimStart() : "";
            if(!text.Contains(' ') || text.Length>500 || text.StartsWith('@') ||
                Regex.IsMatch(text,@"^(everyone|here)\s",RegexOptions.IgnoreCase) ||
                Regex.IsMatch(text,@"[\p{Cc}\p{Cf}<>]"))
            {
                await NotifyPrivate(notify,Invalid);
                return;
            }
            target="name:"+text;
        }
        var key=id.ToString();
        var attempt=new Attempt(current,sent);
        lock(sync)
        {
            if(current==session && capable && pending.Count<24 && attempts.Count<128 &&
                DateTime.UtcNow-sent<=TimeSpan.FromSeconds(10))
            {
                attempts.Add(key,attempt);
                pending.Enqueue(new(id,room,sent,new(GameChat.Clean(name,48),text,actor.ToString(),target,key)));
                previous=Guid.Empty;
                _=Watch(key,attempt,notify,ct);
                return;
            }
        }
        await NotifyPrivate(notify,Unavailable);
    }

    // Called under sync. Only accept receipts for messages offered to this session.
    void UpdateDirect(bool direct,Receipt[]? receipts)
    {
        capable=direct;
        foreach(var attempt in attempts.Values)
            if(!direct || attempt.Session!=session) attempt.Completion.TrySetResult("unknown");
        foreach(var receipt in receipts ?? [])
            if(receipt?.Id!=null && attempts.TryGetValue(receipt.Id,out var attempt) &&
                attempt.Session==session && attempt.Offered)
                attempt.Completion.TrySetResult(receipt.Status);
    }

    bool Ready(Delivery line)
    {
        if(line.Id==null) return true;
        if(!capable || !attempts.TryGetValue(line.Id,out var attempt) || attempt.Session!=session ||
            attempt.Completion.Task.IsCompleted || DateTime.UtcNow-attempt.Sent>TimeSpan.FromSeconds(10)) return false;
        attempt.Offered=true;
        return true;
    }

    async Task Watch(string key,Attempt attempt,Func<string,Task> notify,CancellationToken ct)
    {
        string status;
        try { status=await attempt.Completion.Task.WaitAsync(TimeSpan.FromSeconds(15),ct); }
        catch(TimeoutException) { status="unknown"; }
        catch(OperationCanceledException) { return; }
        finally { lock(sync) attempts.Remove(key); }
        if(status=="dispatched") return;
        await NotifyPrivate(notify,status switch
        {
            "not_found"=>"No connected player matched that target. Your private Admin message was not sent.",
            "ambiguous"=>"Multiple connected players matched. Nothing was sent. Try a Discord mention or reply to a specific player's post.",
            "invalid"=>Invalid,
            _=>"The game did not confirm your private Admin message. Check with the player before resending."
        });
    }

    async Task NotifyPrivate(Func<string,Task> notify,string notice)
    {
        try { await notify(notice); }
        catch(Exception e) { logger.LogWarning("Private Admin feedback unavailable ({Reason})",e.GetType().Name); }
    }
}
