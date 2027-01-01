using System.IO.Compression;
using Npgsql;

namespace GC.Infrastructure;

public static class ServerLogs
{
    public sealed record Disconnect(DateTime At,string? Player,int? Group,int? Code,bool Flagged,string Reason,int Line);
    public sealed record Departures(List<Disconnect> Rows,int? Next);
    public sealed record Entry(int Line,string Level,string Text);
    public sealed record Page(List<Entry> Rows,int? Next);
    public sealed record Launch(Guid Id,DateTime Opened,long Bytes,DateTime? Since,DateTime? Until,int Lines);

    // The native replication codes start at 1 (confirmed by engine kick
    // messages). They are not the zero-based positions of the generated names.
    // A timeout never proves a client crash.
    internal static string Reason(int? group,int? code)=>group switch
    {
        1=>code switch {
            1=>"System failure",2=>"Disconnected",3=>"Connection failed",4=>"Timeout",5=>"Flooded",6=>"Stalled",
            7=>"Service failure",8=>"Join in progress failed",9=>"Server shutdown",10=>"Creation failed",
            11=>"Server unreachable",12=>"Server full",13=>"Protocol mismatch",_=>"Unknown replication reason"
        },
        6=>code switch {
            0=>"Kicked",1=>"Vote kick",2=>"Duplicate player identity",3=>"Banned",4=>"Temporary ban",
            5=>"Friendly fire",6=>"Disruptive behaviour",10=>"Kicked by GM",11=>"Banned by GM",_=>"Player manager"
        },
        2=>"BattlEye initialization",3=>"BattlEye",4=>"Data",5=>"Platform",7=>"SteelShield",
        _=>"Unknown reason"
    };

    public static async Task<Departures> Disconnects(NpgsqlDataSource db,Guid server,Guid mission,int offset,bool flagged,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            SELECT d.observed_at,d.player_name,d.reason_group,d.reason_code,d.flagged,d.line_number
            FROM gc.mission_log_links l JOIN gc.server_disconnects d USING(server_id,log_id)
            WHERE l.server_id=$1 AND l.mission_id=$2
                AND (l.since IS NULL OR d.observed_at>=l.since) AND (l.until IS NULL OR d.observed_at<l.until)
                AND (NOT $3 OR d.flagged)
                AND NOT EXISTS(SELECT FROM gc.deleted_sessions x WHERE x.server_id=$1 AND x.mission_id=$2)
            ORDER BY d.observed_at DESC,d.line_number DESC LIMIT 51 OFFSET $4
            """);
        q.Parameters.AddWithValue(server);q.Parameters.AddWithValue(mission);
        q.Parameters.AddWithValue(flagged);q.Parameters.AddWithValue(offset);
        var rows=new List<Disconnect>();
        await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
        {
            if(rows.Count==50)return new(rows,offset+50);
            int? group=r.IsDBNull(2)?null:r.GetInt32(2),code=r.IsDBNull(3)?null:r.GetInt32(3);
            rows.Add(new(r.GetDateTime(0),r.IsDBNull(1)?null:r.GetString(1),group,code,r.GetBoolean(4),Reason(group,code),r.GetInt32(5)));
        }
        return new(rows,null);
    }

    public static async Task<Launch?> Find(NpgsqlDataSource db,Guid server,Guid mission,CancellationToken ct)
    {
        await using var q=db.CreateCommand("""
            SELECT log_id,opened_at,zip_bytes,since,until,console_lines FROM gc.mission_log_links
            WHERE server_id=$1 AND mission_id=$2 AND available
                AND NOT EXISTS(SELECT FROM gc.deleted_sessions x WHERE x.server_id=$1 AND x.mission_id=$2)
            """);
        q.Parameters.AddWithValue(server);q.Parameters.AddWithValue(mission);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return null;
        return new(r.GetGuid(0),r.GetDateTime(1),r.GetInt64(2),
            r.IsDBNull(3)?null:r.GetDateTime(3),r.IsDBNull(4)?null:r.GetDateTime(4),r.GetInt32(5));
    }

    public static FileStream Open(string archive,Guid server,Launch launch)=>
        ServerLogArchive.Open(archive,server,launch.Id,launch.Bytes);

    public static async Task<Page> Read(string archive,Guid server,Launch launch,string filter,string? search,
        int after,bool entireLaunch,CancellationToken ct)
    {
        var rows=new List<Entry>();
        if(after>=launch.Lines)return new(rows,null);
        await using var source=Open(archive,server,launch);
        using var zip=new ZipArchive(source,ZipArchiveMode.Read,true);
        var entry=zip.Entries.SingleOrDefault(x=>x.FullName.Equals("console.log",StringComparison.OrdinalIgnoreCase))
            ??throw new InvalidDataException("Missing console.");
        await using var input=entry.Open();
        var clock=new EngineLogClock(launch.Opened);
        var section=!entireLaunch && (launch.Since.HasValue || launch.Until.HasValue);
        int? next=null;
        await ServerConsole.Read(input,null,(number,line)=>{
            if(section)
            {
                var at=clock.Observe(line)??clock.Last??launch.Opened;
                if(at<launch.Since)return true;
                if(at>=launch.Until)return false;
            }
            if(number<=after)return true;
            var level=ServerConsole.Severity(line);
            if(filter=="issues" && level is not ("error" or "warning") || filter=="focused" && level=="routine")return true;
            var safe=ServerConsole.Preview(line);
            if(!string.IsNullOrWhiteSpace(search) && !safe.Contains(search,StringComparison.OrdinalIgnoreCase))return true;
            if(rows.Count==100){next=rows[^1].Line;return false;}
            rows.Add(new(number,level,safe));
            return true;
        },ct);
        return new(rows,next);
    }
}
