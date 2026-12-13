using System.Globalization;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Npgsql;

namespace GC.Web;

internal sealed record GamePresence(UserStatus Status, string Text, bool Playing=false)
{
    internal static readonly GamePresence Unknown = new(UserStatus.Idle,"Server status unavailable");
    internal static readonly GamePresence Offline = new(UserStatus.DoNotDisturb,"Server offline");

    internal static async Task<GamePresence> Read(NpgsqlDataSource db,CancellationToken token)
    {
        // Select the latest revision before inspecting closure. Otherwise a finished
        // mission could fall back to its last running snapshot.
        await using var command=db.CreateCommand("""
            SELECT h.process_started_at,now()-h.process_started_at,b.finished,
                   b.header::jsonb->>'missionName',b.header::jsonb->>'connectedPlayers',
                   now()-r.received_at
            FROM gc.game_host_status h
            LEFT JOIN LATERAL (
                SELECT mission_id,revision,header,finished FROM gc.mission_batches
                WHERE server_id=h.server_id AND stream='history'
                  AND started_at>=floor(extract(epoch FROM h.process_started_at))::bigint
                ORDER BY started_at DESC,revision DESC LIMIT 1
            ) b ON true
            LEFT JOIN gc.ingest_receipts r ON r.server_id=h.server_id AND r.stream='history'
                AND r.recording_id=b.mission_id AND r.revision=b.revision
            WHERE h.checked_at>now()-interval '45 seconds'
            """);
        await using var row=await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return Unknown;
        if (row.IsDBNull(0)) return Offline;
        if (row.IsDBNull(2)) return row.GetTimeSpan(1)<TimeSpan.FromMinutes(3)
            ? new(UserStatus.Idle,"Server starting") : Unknown;
        if (row.GetBoolean(2)) return new(UserStatus.Idle,"Mission ended");
        if (row.IsDBNull(4) || !int.TryParse(row.GetString(4),out var count) || count<0 || row.IsDBNull(5))
            return Unknown;
        // GC Lobby publishes population changes and 30-second occupied snapshots.
        // An empty server can stay silent indefinitely while its process is alive.
        if (count>0 && row.GetTimeSpan(5)>TimeSpan.FromSeconds(100)) return Unknown;
        return Online(row.IsDBNull(3) ? "" : row.GetString(3),count);
    }

    internal static GamePresence Online(string mission,int count)
    {
        var title=Regex.Replace(mission,@"[\s\p{Cc}]+"," ").Trim();
        if (title.Length==0) title="Arma Reforger";
        var suffix=$" · {count} " + (count==1 ? "player" : "players");
        var limit=128-suffix.Length;
        if (title.Length>limit)
        {
            var end=StringInfo.ParseCombiningCharacters(title).Last(i=>i<limit);
            title=title[..end].TrimEnd()+"…";
        }
        return new(UserStatus.Online,title+suffix,true);
    }

    internal async Task Publish(DiscordSocketClient client, GamePresence? previous)
    {
        if (previous?.Status!=Status) await client.SetStatusAsync(Status);
        if (Playing) await client.SetGameAsync(Text);
        else await client.SetCustomStatusAsync(Text);
    }
}
