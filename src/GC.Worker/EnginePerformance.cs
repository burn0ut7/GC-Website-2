using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace GC.Worker;

// Project the numeric -logStats fields from the same bounded tail as ServerSample.
// Never persist arbitrary console text, paths, player names, command lines or network addresses.
internal sealed class EnginePerformance(DateTime started)
{
    internal sealed record Frame(DateTime at, double fps, double avg, double min, double max,
        long? memory, int? players, int? ai, int? vehicles, int warnings, int errors);

    // Newer builds include extra frame statistics (mean/median) and counters
    // such as AIChar. Parse only named numeric fields, independently of order.
    private const RegexOptions Flags=RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex stats=new(
        @"^\d\d:\d\d:\d\d\.\d{3}\s+[A-Z0-9_]+\s*(?:\([A-Z]\)\s*)?:\s*FPS:\s*(\d{1,6}(?:\.\d+)?)\s*,\s*frame time\s*:?\s*\(([^()]*)\)",Flags);
    private static readonly Regex duration=new(
        @"(?:^|[,;])\s*(avg|min|max)\s*:\s*(\d{1,6}(?:\.\d+)?)\s*ms\b",Flags);
    private static readonly Regex counters=new(
        @",\s*(?:Mem:\s*(\d{1,14})\s*kB\b|Players?:\s*(\d{1,6})\b|AI:\s*(\d{1,8})\b|Veh:\s*(\d{1,8})\b)",Flags);
    private static readonly Regex severity = new(@"^\d\d:\d\d:\d\d\.\d{3}\s+[A-Z_]+\s*\(([WE])\)\s*:",RegexOptions.NonBacktracking);
    private readonly Queue<Frame> pending = new();
    private DateTime? lastTime;
    private bool utcLog;
    private int warnings,errors;
    internal long Candidates { get; private set; }
    internal long Parsed { get; private set; }
    internal long InvalidTime { get; private set; }
    internal IReadOnlyCollection<Frame> Pending => pending;

    // Logs contain a clock, not a date. Match the first line to process start, then
    // roll the clock forward at midnight even when the worker catches up after a restart.
    private DateTime Timestamp(TimeSpan clock)
    {
        var anchor=lastTime ?? started;
        DateTime Near(bool utc)
        {
            var date=(utc ? anchor : anchor.ToLocalTime()).Date;
            var instant=(date+clock).ToUniversalTime();
            if (instant<anchor.AddHours(-12)) instant=instant.AddDays(1);
            if (instant>anchor.AddHours(12)) instant=instant.AddDays(-1);
            return instant;
        }
        if (lastTime is null) utcLog=(Near(true)-started).Duration() < (Near(false)-started).Duration();
        var at=Near(utcLog);
        if (at>=started.AddSeconds(-1) && at<=DateTime.UtcNow.AddMinutes(1)) lastTime=at;
        return at;
    }

    internal void Observe(string line)
    {
        if (line.Length is <16 or >8192 || line[2]!=':' || line[5]!=':' || line[8]!='.') return;
        var isStats=line.Contains("FPS:",StringComparison.OrdinalIgnoreCase)
            && line.Contains("frame time",StringComparison.OrdinalIgnoreCase);
        if(isStats)Candidates++;
        if (lastTime==null || isStats)
        {
            if(!TimeSpan.TryParseExact(line.AsSpan(0,12),@"hh\:mm\:ss\.fff",CultureInfo.InvariantCulture,out var clock)) return;
            var at=Timestamp(clock);
            if (isStats)
            {
                var match=stats.Match(line);
                if (!match.Success) return;
                if (at<started.AddSeconds(-1) || at>DateTime.UtcNow.AddMinutes(1)) {InvalidTime++;return;}
                double? avg=null,min=null,max=null;
                foreach(Match field in duration.Matches(match.Groups[2].Value))
                {
                    var value=double.Parse(field.Groups[2].Value,CultureInfo.InvariantCulture);
                    switch(field.Groups[1].Value.ToLowerInvariant())
                    {
                        case "avg":avg=value;break;
                        case "min":min=value;break;
                        case "max":max=value;break;
                    }
                }
                var fps=double.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture);
                if(avg is null || min is null || max is null || fps>100000 || avg>600000 || max>600000 || min>max)return;
                long? memory=null;
                int? players=null,ai=null,vehicles=null;
                foreach(Match field in counters.Matches(line,match.Length))
                {
                    if(long.TryParse(field.Groups[1].Value,out var kb))memory=kb;
                    else if(int.TryParse(field.Groups[2].Value,out var count))players=count;
                    else if(int.TryParse(field.Groups[3].Value,out var units))ai=units;
                    else if(int.TryParse(field.Groups[4].Value,out var veh))vehicles=veh;
                }
                if (pending.Count>=4096) pending.Dequeue();
                Parsed++;
                pending.Enqueue(new(at,fps,avg.Value,min.Value,max.Value,memory,players,ai,vehicles,warnings,errors));
                warnings=errors=0;
                return;
            }
        }
        if (line.AsSpan(12,Math.Min(48,line.Length-12)).Contains('(') && severity.Match(line) is {Success:true} hit)
        {
            if (hit.Groups[1].Value=="W") warnings++; else errors++;
        }
    }

    internal async Task Flush(NpgsqlDataSource db,Guid server,CancellationToken token)
    {
        if (pending.Count==0 || server==Guid.Empty) return;
        var batch=pending.Take(2048).ToArray();
        await using var write=db.CreateCommand("""
            INSERT INTO gc.server_performance(server_id,process_started_at,measured_at,fps,average_ms,minimum_ms,maximum_ms,
                memory_kb,players,ai,vehicles,warnings,errors)
            SELECT $1,$2,x.at,fps,avg,min,max,memory,players,ai,vehicles,warnings,errors
            FROM jsonb_to_recordset($3::jsonb) x(at timestamptz,fps real,avg real,min real,max real,
                memory bigint,players int,ai int,vehicles int,warnings int,errors int)
            ON CONFLICT DO NOTHING
            """);
        write.Parameters.AddWithValue(server);
        write.Parameters.AddWithValue(started);
        write.Parameters.AddWithValue(JsonSerializer.Serialize(batch));
        write.CommandTimeout=5;
        await write.ExecuteNonQueryAsync(token);
        for(var i=0;i<batch.Length;i++) pending.Dequeue();
    }
}
