using System.Globalization;

namespace GC.Infrastructure;

public sealed class EngineLogClock(DateTime started)
{
    public DateTime? Last {get;private set;}
    private bool utcLog;

    // Logs contain a clock, not a date. Match the first line to process start, then
    // roll the clock forward at midnight even when the worker catches up after a restart.
    public DateTime? Observe(string line)
    {
        if(line.Length<12 || line[2]!=':' || line[5]!=':' || line[8]!='.' ||
            !TimeSpan.TryParseExact(line.AsSpan(0,12),@"hh\:mm\:ss\.fff",CultureInfo.InvariantCulture,out var clock))return null;
        var anchor=Last ?? started;
        DateTime Near(bool utc)
        {
            var date=(utc ? anchor : anchor.ToLocalTime()).Date;
            var instant=(date+clock).ToUniversalTime();
            if (instant<anchor.AddHours(-12)) instant=instant.AddDays(1);
            if (instant>anchor.AddHours(12)) instant=instant.AddDays(-1);
            return instant;
        }
        if (Last is null) utcLog=(Near(true)-started).Duration() < (Near(false)-started).Duration();
        var at=Near(utcLog);
        if (at>=started.AddSeconds(-1) && at<=DateTime.UtcNow.AddMinutes(1)) Last=at;
        return at;
    }
}
