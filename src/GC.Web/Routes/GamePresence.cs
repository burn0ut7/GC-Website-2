using System.Globalization;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Npgsql;

namespace GC.Web;

internal sealed record GamePresence(UserStatus Status, string Text, bool Playing=false,
    string? Phase=null, int? Players=null, Guid? Session=null)
{
    internal static readonly GamePresence Unknown = new(UserStatus.Idle,"Server status unavailable");
    internal static readonly GamePresence Offline = new(UserStatus.DoNotDisturb,"Server offline");
    internal static readonly GamePresence Waiting = new(UserStatus.Online,"Server online · Waiting for mission data");

    internal static async Task<GamePresence> Read(NpgsqlDataSource db,CancellationToken token,Guid? activeSession=null)
    {
        // Select the latest revision before inspecting closure. Otherwise a finished
        // mission could fall back to its last running snapshot.
        await using var command=db.CreateCommand("""
            SELECT h.process_started_at,now()-h.process_started_at,b.finished,
                   b.header::jsonb->>'missionName',b.header::jsonb->>'connectedPlayers',
                   now()-r.received_at,b.header::jsonb #>> '{phases,-1,phase}',b.mission_id,h.max_players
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
        // The fresh host check determines the dot, even between missions.
        if (row.IsDBNull(2)) return row.GetTimeSpan(1)<TimeSpan.FromMinutes(3)
            ? new(UserStatus.Online,"Server starting") : Waiting;
        var session=row.GetGuid(7);
        if (activeSession!=null && session!=activeSession) return Waiting;
        if (row.GetBoolean(2)) return new(UserStatus.Online,"Server online · Mission ended");
        if (row.IsDBNull(4) || !int.TryParse(row.GetString(4),out var count) || count<0 || row.IsDBNull(5))
            return Waiting;
        var phase=row.IsDBNull(6) ? null : row.GetString(6);
        // Occupied snapshots stop at mission end. A live poll for the same
        // session confirms a long debrief. Empty servers can also stay silent.
        if (count>0 && row.GetTimeSpan(5)>TimeSpan.FromSeconds(100) &&
            !(phase=="POSTGAME" && activeSession==session)) return Waiting;
        return Online(row.IsDBNull(3) ? "" : row.GetString(3),count,phase,session,
            row.IsDBNull(8) ? null : row.GetInt32(8));
    }

    internal static GamePresence Online(string mission,int count,string? phase=null,Guid? session=null,int? capacity=null)
    {
        var label=phase switch {
            "PREGAME"=>"Preview", "SLOTTING"=>"Slotting", "BRIEFING"=>"Briefing",
            "GAME"=>"Game", "POSTGAME"=>"Debrief", _=>null
        };
        var title=Regex.Replace(mission,@"[\s\p{Cc}]+"," ").Trim();
        // Keep the mission mode, but show only live occupancy in the activity.
        title=Regex.Replace(title,
            @"^(CO[_ -]?TVT|CO[ -]?OP|TVT|TBT|GCTC|TRNG|LOL|TEST|BROKEN) *(?:\((?:[0-9]{1,5}(?: *[-–—] *[0-9]{1,5})?|∞)\)|[0-9]{1,5}) (?=\S)",
            "$1 ",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if (title.Length==0) title="Arma Reforger";
        var suffix=capacity is >0 && capacity>=count ? $" ({count}/{capacity})" :
            $" · {count} " + (count==1 ? "player" : "players");
        if (label!=null) suffix+=" · "+label;
        var limit=128-suffix.Length;
        if (title.Length>limit)
        {
            var end=StringInfo.ParseCombiningCharacters(title).Last(i=>i<limit);
            title=title[..end].TrimEnd()+"…";
        }
        return new(UserStatus.Online,title+suffix,true,label,count,session);
    }

    internal async Task Publish(DiscordSocketClient client, GamePresence? previous)
    {
        if (previous?.Status!=Status) await client.SetStatusAsync(Status);
        if (Playing) await client.SetGameAsync(Text);
        else await client.SetCustomStatusAsync(Text);
    }
}
