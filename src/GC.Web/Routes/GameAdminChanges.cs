namespace GC.Web;

// A watch only invalidates a previous lookup. It can never grant or renew a role.
// Opaque, process-local receipts also make a web restart invalidate every old lookup.
internal sealed class GameAdminChanges
{
    private sealed class Subscription(string steam)
    {
        public readonly string Steam = steam;
        public string? Discord;
        public bool Ready;
        public string? AdminRole;
        public string? MemberRole;
        public bool Allowed;
        public bool Member;
        public DateTime LastSeen = DateTime.UtcNow;
        public readonly HashSet<TaskCompletionSource> Waiters = [];
    }

    private readonly Dictionary<Guid, Subscription> watches = [];

    public int WaitingPlayers
    {
        get { lock (watches) return watches.Values.Count(entry => entry.Waiters.Count > 0); }
    }

    public Guid Start(string steam)
    {
        lock (watches)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-3);
            foreach (var (key, entry) in watches.Where(p => p.Value.LastSeen < cutoff).ToArray())
                Remove(key, entry);
            if (watches.Count >= 2048)
            {
                var oldest = watches.MinBy(p => p.Value.LastSeen);
                Remove(oldest.Key, oldest.Value);
            }
            var id = Guid.NewGuid();
            watches.Add(id, new(steam));
            return id;
        }
    }

    public void Bind(Guid id, string subject)
    {
        lock (watches)
            if (watches.TryGetValue(id, out var entry)) entry.Discord = subject;
    }

    // Register before the reads, so an event racing the lookup cannot be lost.
    public bool Complete(Guid id, string? admin, string? member, HashSet<string>? assigned)
    {
        lock (watches)
        {
            if (!watches.TryGetValue(id, out var entry)) return false;
            entry.AdminRole = admin;
            entry.MemberRole = member;
            entry.Allowed = admin != null && assigned?.Contains(admin) == true;
            entry.Member = member != null && assigned?.Contains(member) == true;
            entry.Ready = true;
            return true;
        }
    }

    public void MemberChanged(string discord, HashSet<string> roles)
    {
        lock (watches)
        {
            foreach (var (id, entry) in watches.Where(p => p.Value.Discord == discord).ToArray())
            {
                if (!entry.Ready || (entry.AdminRole != null && roles.Contains(entry.AdminRole) != entry.Allowed)
                    || (entry.MemberRole != null && roles.Contains(entry.MemberRole) != entry.Member))
                    Remove(id, entry);
            }
        }
    }

    private void Remove(Guid id, Subscription entry)
    {
        watches.Remove(id);
        foreach (var waiter in entry.Waiters) waiter.TrySetResult();
    }

    public void Invalidate(string? steam = null)
    {
        lock (watches)
        {
            foreach (var (id, entry) in watches.ToArray())
                if (steam == null || entry.Steam == steam)
                    Remove(id, entry);
        }
    }

    public async Task<Guid[]> Wait(Guid[] ids, CancellationToken ct)
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (watches)
        {
            var missing = ids.Where(id => !watches.ContainsKey(id)).ToArray();
            if (missing.Length > 0) return missing;
            var now = DateTime.UtcNow;
            foreach (var id in ids)
            {
                watches[id].LastSeen = now;
                watches[id].Waiters.Add(wake);
            }
        }
        try { await wake.Task.WaitAsync(TimeSpan.FromSeconds(35), ct); }
        catch (TimeoutException) { }
        finally
        {
            lock (watches)
                foreach (var id in ids)
                    if (watches.TryGetValue(id, out var entry)) entry.Waiters.Remove(wake);
        }
        lock (watches) return ids.Where(id => !watches.ContainsKey(id)).ToArray();
    }
}
