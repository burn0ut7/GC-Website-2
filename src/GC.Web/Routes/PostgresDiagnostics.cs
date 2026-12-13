using System.Diagnostics.Eventing.Reader;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GC.Web;

internal static class PostgresDiagnostics
{
    internal static IResult Report(HttpContext http, IConfiguration config)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            startup = StartupLogs(config["Storage:DataDirectory"]),
            applicationErrors = ApplicationErrors(),
            protection = Protection(config["Storage:DataDirectory"]),
            verification = Protection(config["Storage:DataDirectory"], "postgres-protection-check.json"),
            workload = Protection(config["Storage:DataDirectory"], "postgres-protection-workload.json"),
            activation = Protection(config["Storage:DataDirectory"], "postgres-activation.json"),
            serving = Protection(config["Storage:DataDirectory"], "postgres-protection-serving.json"),
            remoteThreads = RemoteThreads(config["Storage:DataDirectory"]),
            probe = ReadProbe(config["Storage:DataDirectory"])
        });
    }

    private sealed record ProtectionReport(string Status, DateTime Utc, int Probes, int Failures,
        int Traced, int External, int Connections, bool? ScanRequested, bool? ScanCompleted,
        int? Guarded, int? Older, int? Unconfirmed, int? Matching, string? Isolation, int? Faults, bool? Stopped,
        int? CodeBlocks, int? ServingCodeBlocks, DateTime? LastBlockUtc, bool? BlockSampleLimited);

    // A snapshot from the deployment task. Do not forward arbitrary contents from disk to Actions.
    private static object Protection(string? data, string name = "postgres-protection.json")
    {
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data) || Directory.GetParent(data) is not {} root)
            return new { status = "not_configured" };
        try
        {
            using var stream = File.OpenRead(Path.Combine(root.FullName, name));
            if (stream.Length > 4096) return new { status = "oversize" };
            var report = JsonSerializer.Deserialize<ProtectionReport>(stream, JsonSerializerOptions.Web);
            if (report?.Isolation is not (null or "initializing" or "starting" or "policy_check" or "testing" or "completed"))
                return new { status = "invalid" };
            if (report?.Status is "package_mismatch" or "cluster_mismatch" or "unavailable" or "policy_check"
                or "existing_policy" or "policy_install" or "protected" or "trace_unavailable" or "rollback_pending" or "rolled_back" or "sampled"
                or "preflight" or "busy" or "already_started" or "restarting" or "activated" or "sampling")
                return report;
            return new { status = "invalid" };
        }
        catch (FileNotFoundException) { return new { status = "not_recorded" }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { return new { status = e.GetType().Name }; }
    }

    private sealed record TraceThread(int Target, int Creator, string? Image, int Thread, string? StartLow16);
    private sealed record TraceSource(int Creator, string Image, string? Company, string? Product, string? Version, string[] Services,
        bool? WindowsSystemImage, string? Parent, string? ComId, string? ComName);
    private sealed record TraceReport(string Status, DateTime Utc, int Probes, int Failures, TraceThread[] Threads, TraceSource[]? Sources);

    private static object ReadProbe(string? data)
    {
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data) || Directory.GetParent(data) is not {} root)
            return new { status = "not_configured" };
        try
        {
            var path = Path.Combine(root.FullName, "postgres-probe-threads-v2.json");
            using var stream = File.OpenRead(File.Exists(path) ? path : Path.Combine(root.FullName, "postgres-probe-threads.json"));
            if (stream.Length > 256 * 1024) return new { status = "oversize" };
            using var reader = new StreamReader(stream);
            return (object?)JsonSerializer.Deserialize<TraceReport>(reader.ReadToEnd(), JsonSerializerOptions.Web)
                ?? new { status = "empty" };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { return new { status = e.GetType().Name }; }
    }

    // Sysmon can attribute externally created threads to a source executable if its event 8 was enabled.
    private static object RemoteThreads(string? data)
    {
        if (!OperatingSystem.IsWindows()) return new { status = "not_windows" };
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data) || Directory.GetParent(data) is not {} root)
            return new { status = "not_configured" };
        var target = Path.Combine(root.FullName, "tools", "pgsql", "bin", "postgres.exe");
        if (target.Contains('\'')) return new { status = "unsupported_path" };
        try
        {
            var query = new EventLogQuery("Microsoft-Windows-Sysmon/Operational", PathType.LogName,
                $"*[System[EventID=8] and EventData[Data[@Name='TargetImage']='{target}']]")
                { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var threads = new List<object>();
            while (threads.Count < 20)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                var dataFields = XDocument.Parse(record.ToXml()).Descendants().Where(e => e.Name.LocalName == "Data");
                string? Field(string name) => dataFields.FirstOrDefault(e => (string?)e.Attribute("Name") == name)?.Value;
                threads.Add(new { utc = record.TimeCreated?.ToUniversalTime(), source = Path.GetFileName(Field("SourceImage")),
                    targetPid = Field("TargetProcessId"), threadId = Field("NewThreadId") });
            }
            return new { status = "ok", threads };
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or SecurityException)
        { return new { status = e.GetType().Name }; }
    }

    // Return only supervisor-generated signals. SQL and client detail can appear in the same file.
    private static object StartupLogs(string? data)
    {
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data) || Directory.GetParent(data) is not {} root)
            return new { status = "not_configured" };
        try
        {
            var folder = new DirectoryInfo(Path.Combine(root.FullName, "postgres-logs"));
            var files = folder.EnumerateFiles("gc-startup-*.log")
                .Where(f => Regex.IsMatch(f.Name, @"^gc-startup-\d{8}-\d{6}-\d{7}\.log$"))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).Take(12);
            var logs = new List<object>();
            foreach (var file in files)
            {
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = stream.Length;
                stream.Position = Math.Max(0, length - 65536);
                using var reader = new StreamReader(stream);
                if (stream.Position > 0) reader.ReadLine();
                var signals = new List<string>();
                while (stream.Position <= length && reader.ReadLine() is {} line)
                {
                    var match = Regex.Match(line, @"^[^\r\n]{0,90}\[\d+\] LOG:  ((?:[\w -]+ process|background worker ""[\w -]+"") \(PID \d+\) was terminated by exception 0x[0-9A-Fa-f]+|shutting down due to startup process failure|database system is ready to accept connections)\s*$");
                    if (match.Success) signals.Add(match.Groups[1].Value);
                }
                logs.Add(new { file.Name, bytes = length, signals = signals.TakeLast(10) });
            }
            return new { status = "ok", logs };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        { return new { status = e.GetType().Name }; }
    }

    private static object ApplicationErrors()
    {
        if (!OperatingSystem.IsWindows()) return new { status = "not_windows" };
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName,
                "*[System[Provider[@Name='Application Error'] and EventID=1000] and EventData[Data='postgres.exe']]")
                { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var faults = new List<object>();
            while (faults.Count < 20)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                var fields = XDocument.Parse(record.ToXml()).Descendants()
                    .Where(e => e.Name.LocalName == "Data").ToArray();
                string? Field(string name, int index) =>
                    fields.FirstOrDefault(e => (string?)e.Attribute("Name") == name)?.Value ??
                    fields.ElementAtOrDefault(index)?.Value;
                if (!string.Equals(Field("AppName", 0), "postgres.exe", StringComparison.OrdinalIgnoreCase)) continue;
                faults.Add(new { utc = record.TimeCreated?.ToUniversalTime(), version = Field("AppVersion", 1),
                    module = Path.GetFileName(Field("ModuleName", 3)), moduleVersion = Field("ModuleVersion", 4),
                    code = Field("ExceptionCode", 6), offset = Field("FaultingOffset", 7), pid = Field("ProcessId", 8) });
            }
            return new { status = "ok", faults };
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or SecurityException)
        { return new { status = e.GetType().Name }; }
    }
}
