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

    private static readonly Regex stats = new(
        @"^\d\d:\d\d:\d\d\.\d{3}\s+[A-Z_]+\s*:\s*FPS:\s*(\d{1,6}(?:\.\d+)?),\s*frame time\s*\(avg:\s*(\d{1,6}(?:\.\d+)?)\s*ms,\s*min:\s*(\d{1,6}(?:\.\d+)?)\s*ms,\s*max:\s*(\d{1,6}(?:\.\d+)?)\s*ms\)" +
        @"(?:,\s*Mem:\s*(\d{1,14})\s*kB)?(?:,\s*Players?:\s*(\d{1,6}))?(?:,\s*AI:\s*(\d{1,8}))?(?:,\s*Veh:\s*(\d{1,8}))?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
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
                double Metric(int i)=>double.Parse(match.Groups[i].Value,CultureInfo.InvariantCulture);
                int? Count(int i)=>int.TryParse(match.Groups[i].Value,out var n) ? n : null;
                var fps=Metric(1);var avg=Metric(2);var min=Metric(3);var max=Metric(4);
                if (fps>100000 || avg>600000 || max>600000 || min>max) return;
                if (pending.Count>=4096) pending.Dequeue();
                Parsed++;
                pending.Enqueue(new(at,fps,avg,min,max,long.TryParse(match.Groups[5].Value,out var kb)?kb:null,
                    Count(6),Count(7),Count(8),warnings,errors));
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
