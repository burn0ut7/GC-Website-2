using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace GC.Web;

// Send only invalidations. Each viewer reloads their own authorized roster.
internal static class EventRosterChanges
{
    private static readonly Dictionary<Guid, HashSet<Channel<bool>>> watchers = [];

    internal static async IAsyncEnumerable<string> Subscribe(Guid id, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<bool>(1);
        lock (watchers)
        {
            if (!watchers.TryGetValue(id, out var group)) watchers[id] = group = [];
            group.Add(channel);
        }
        try
        {
            // A snapshot after subscription covers changes during connection/reconnection.
            yield return "refresh";
            await foreach (var change in channel.Reader.ReadAllAsync(ct)) yield return "refresh";
        }
        finally
        {
            lock (watchers)
            {
                var group = watchers[id];
                group.Remove(channel);
                if (group.Count == 0) watchers.Remove(id);
            }
        }
    }

    internal static void Publish(Guid id)
    {
        lock (watchers)
            if (watchers.TryGetValue(id, out var group))
                foreach (var channel in group) channel.Writer.TryWrite(true);
    }
}
