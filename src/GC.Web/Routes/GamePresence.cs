using System.Globalization;
using System.Text.RegularExpressions;
using Discord;
using Discord.WebSocket;
using Npgsql;

namespace GC.Web;

internal sealed record ServerStatus(GamePresence Presence,DateTime Checked,string? Mission=null,
    int? Capacity=null,string[]? Names=null);

internal sealed record GamePresence(UserStatus Status, string Text, bool Playing=false,
    string? Phase=null, int? Players=null, Guid? Session=null)
{
    internal static readonly GamePresence Unknown = new(UserStatus.Idle,"Server status unavailable");
    internal static readonly GamePresence Offline = new(UserStatus.DoNotDisturb,"Server offline");
    internal static readonly GamePresence Waiting = new(UserStatus.Online,"Server online · Waiting for mission data");

    internal static async Task<GamePresence> Read(NpgsqlDataSource db,CancellationToken token,Guid? activeSession=null)
        => (await Snapshot(db,token,activeSession)).Presence;

    internal static async Task<ServerStatus> Snapshot(NpgsqlDataSource db,CancellationToken token,Guid? activeSession=null)
    {
        // Select the latest revision before inspecting closure. Otherwise a finished
        // mission could fall back to its last running snapshot.
        await using var command=db.CreateCommand("""
            SELECT h.process_started_at,now()-h.process_started_at,b.finished,
                   b.header::jsonb->>'missionName',b.header::jsonb->>'connectedPlayers',
                   now()-r.received_at,b.header::jsonb #>> '{phases,-1,phase}',b.mission_id,
                   coalesce((h.live->>'capacity')::int,h.max_players),h.checked_at,
                   h.live->>'mission',h.live->>'phase',(h.live->>'count')::int,
                   ARRAY(SELECT jsonb_array_elements_text(nullif(h.live->'names','null'::jsonb))),now()-h.checked_at
            FROM gc.game_host_status h
            LEFT JOIN LATERAL (
                SELECT mission_id,revision,header,finished FROM gc.mission_batches
                WHERE server_id=h.server_id AND stream='history'
                  AND started_at>=floor(extract(epoch FROM h.process_started_at))::bigint
                ORDER BY started_at DESC,revision DESC LIMIT 1
            ) b ON true
            LEFT JOIN gc.ingest_receipts r ON r.server_id=h.server_id AND r.stream='history'
                AND r.recording_id=b.mission_id AND r.revision=b.revision
            """);
        await using var row=await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token)) return new(Unknown,DateTime.UtcNow);
        var time=row.GetDateTime(9);
        if (row.GetTimeSpan(14)>TimeSpan.FromSeconds(45)) return new(Unknown,time);
        if (row.IsDBNull(0)) return new(Offline,time);
        int? capacity=row.IsDBNull(8) ? null : row.GetInt32(8);
        int? connected=row.IsDBNull(12) ? null : row.GetInt32(12);
        var names=row.GetFieldValue<string[]>(13);
        var world=row.IsDBNull(10) ? null : row.GetString(10);
        var state=row.IsDBNull(11) ? null : row.GetString(11);
        ServerStatus Host(GamePresence fallback)
        {
            if (connected is not int online) return new(fallback,time);
            return new(Online(world ?? "",online,state,capacity:capacity),time,world,capacity,
                names.Length==online ? names : null);
        }
        if (row.IsDBNull(2)) return Host(row.GetTimeSpan(1)<TimeSpan.FromMinutes(3)
            ? new(UserStatus.Online,"Server starting") : Waiting);
        var session=row.GetGuid(7);
        if (activeSession!=null && session!=activeSession) return Host(Waiting);
        if (row.GetBoolean(2)) return Host(new(UserStatus.Online,"Server online · Mission ended"));
        if (row.IsDBNull(4) || !int.TryParse(row.GetString(4),out var count) || count<0 || row.IsDBNull(5))
            return Host(Waiting);
        var phase=row.IsDBNull(6) ? null : row.GetString(6);
        if ((count>0 || connected>0) && row.GetTimeSpan(5)>TimeSpan.FromSeconds(100) &&
            !(phase=="POSTGAME" && activeSession==session)) return Host(Waiting);
        var mission=row.IsDBNull(3) ? world : row.GetString(3);
        count=connected ?? count;
        return new(Online(mission ?? "",count,phase ?? state,session,capacity),time,mission,capacity,
            names.Length==count ? names : null);
    }

    internal static GamePresence Online(string mission,int count,string? phase=null,Guid? session=null,int? capacity=null)
    {
        var label=phase switch {
            "PREGAME"=>"Preview", "SLOTTING"=>"Slotting", "BRIEFING"=>"Briefing",
            "LOADING"=>"Loading", "GAME"=>"Game", "POSTGAME"=>"Debrief", _=>null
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
