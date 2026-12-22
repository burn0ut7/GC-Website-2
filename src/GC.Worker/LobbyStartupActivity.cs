using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GC.Worker;

// Read only startup milestones. Engine logs include credentials, addresses and unrelated resource errors.
internal sealed class LobbyStartupActivity(string runDirectory, string scenario) : IDisposable
{
    private readonly Tail transcript = new(Path.Combine(runDirectory, "launcher.log"));
    private Tail? engine;
    private string? diagnostic;
    private string? pid;
    private Guid? launchId;
    private enum Phase { Preparing, Starting, CheckingMods, Downloading, ModsReady, LoadingWorld, WorldLoaded, Online, Acknowledged }
    private Phase phase;
    private readonly List<Mod> mods = new();
    private sealed record Mod(string name, int? percent, int? receivedMB = null, int? totalMB = null);
    private string? activeMod;
    public string? LastDownload => activeMod;
    private string? downloadSpeed;
    private const string Name = @"[\p{L}\p{N}][\p{L}\p{N} ._'&()+:#/-]{0,95}";
    private static readonly Regex download = new(@"\bBACKEND\s*:\s*Addon Download started [0-9A-Fa-f]{16} - (" + Name + @")\s*$");
    private static readonly Regex percent = new(@"\bBACKEND\s*:\s*(" + Name + @"): \[[= >._-]*\]\s*(100|[1-9]?\d)%(?: (\d{1,8})/(\d{1,8}) MB)?");
    private static readonly Regex speed = new(@"\bBACKEND\s*:\s*Download speed (\d{1,10}(?:\.\d{1,4})? [KMG]?B/s)\s*$");
    private static readonly Regex started = new(@"^Started Reforger PID (\d+)\. Launch diagnostics: (.+?gc-launch\.log)");
    private string? lastPublished;
    private string? updateState;
    private int? updatePercent;
    private static readonly Regex steamProgress = new(
        @"^Update state \(0x[0-9a-f]+\) (downloading|staging|committing|verifying update|validating|preallocating), progress: (100|[0-9]{1,2})(?:\.\d+)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public string? Failure { get; private set; }
    public string? ModIssue { get; private set; }

    public string? Read()
    {
        try
        {
            transcript.ReadLines(ObserveLauncher);
            if (engine is null && diagnostic is not null) FindEngineLog();
            engine?.ReadLines(Observe);
        }
        catch (IOException) { } // A file may be locked or rotating while the game is writing.
        catch (UnauthorizedAccessException) { }
        if (phase == Phase.Preparing && updateState is null) return null;
        var json = JsonSerializer.Serialize(new {
            startup = new { phase = phase.ToString(), mods, activeMod, downloadSpeed, modIssue=ModIssue },
            serverUpdate = updateState is null ? null : new { state = updateState, percent = updatePercent }
        });
        return json == lastPublished ? null : json;
    }

    public void Published(string json) => lastPublished = json;

    private void FindEngineLog()
    {
        // Match the request transcript's PID and scenario first, then the engine's unique launch ID.
        if (launchId is null)
        {
            using var diag = Open(diagnostic!);
            var header = new char[8192];
            string content = new(header, 0, diag.ReadBlock(header, 0, header.Length));
            if (!content.Split('\n').Any(line => line.TrimEnd('\r') == "Scenario: " + scenario) ||
                !content.Contains($"Started Reforger PID {pid}.", StringComparison.Ordinal)) return;
            var match = Regex.Match(content, @"^Launch: ([\da-fA-F-]{36}) at ");
            if (!Guid.TryParse(match.Groups[1].Value, out var id)) return;
            launchId = id;
        }
        string logs = Path.Combine(Path.GetDirectoryName(diagnostic!)!, "logs");
        foreach (var folder in new DirectoryInfo(logs).EnumerateDirectories().OrderByDescending(d => d.Name).Take(4))
        {
            string file = Path.Combine(folder.FullName, "console.log");
            if (!File.Exists(file)) continue;
            using var reader = Open(file);
            var header = new char[65536];
            string content = new(header, 0, reader.ReadBlock(header, 0, header.Length));
            if (!content.Contains("-gcLaunchId " + launchId, StringComparison.OrdinalIgnoreCase)) continue;
            engine = new Tail(file);
            return;
        }
    }

    private void ObserveLauncher(string line)
    {
        if (line.Length > 8192) return;
        line = line.Trim();
        if (line == "Checking for Arma Reforger Server updates with SteamCMD.")
            (updateState,updatePercent) = ("checking",null);
        else if (line == "Arma Reforger Server is up to date.")
            (updateState,updatePercent) = (updateState == "updated" ? "updated" : "current",null);
        else if (line.StartsWith("Cannot find SteamCMD:", StringComparison.Ordinal) ||
                 line.StartsWith("SteamCMD server update failed (exit code ", StringComparison.Ordinal))
        {
            (updateState,updatePercent) = ("failed",null);
            Failure = line.StartsWith("Cannot find",StringComparison.Ordinal)
                ? "SteamCMD is missing on the game host. Mission launch stopped."
                : "SteamCMD could not update the server. Check the mission launcher log on the game host.";
        }
        else if (updateState is "checking" or "updating" or "verifying")
        {
            // SteamCMD's own startup also prints percentages and "Verifying installation".
            // Only app_update records refer to the dedicated server.
            if (line == "Success! App '1874900' already up to date.")
                (updateState,updatePercent) = ("current",null);
            else if (line == "Success! App '1874900' fully installed.")
                (updateState,updatePercent) = ("updated",null);
            else if (steamProgress.Match(line) is { Success:true } match)
            {
                var phase = match.Groups[1].Value.ToLowerInvariant();
                updateState = phase is "verifying update" or "validating" ? "verifying" : "updating";
                updatePercent = int.Parse(match.Groups[2].Value);
            }
        }
        Observe(line);
    }

    private void Observe(string line)
    {
        if (line.Length > 8192) return;
        // A failed download can be retried or optional. Report it without killing a viable server.
        if (Regex.Match(line, @"(?i)\bBACKEND\s*(?:\(E\)|\(W\))?\s*:\s*(?=[^\r\n]*(?:addon|mod |download))(?=[^\r\n]*(?:fail|unavailable|not found|corrupt|error))[^\r\n]*?\b([0-9a-f]{16})\b") is {Success:true} issue)
            ModIssue="Workshop problem with "+issue.Groups[1].Value.ToUpperInvariant()+". Check the download or switch the mod off and retry.";
        if(line.Contains("Unable to read the mission header",StringComparison.Ordinal) || line.Contains("has no readable ",StringComparison.Ordinal) && line.Contains("data.pak",StringComparison.Ordinal))
            ModIssue="The mission header is missing or unreadable. Check the published mission package.";
        if (line.Trim() == "Published Workshop mission requirements differ from the selected header.")
        {
            Failure = "GC Lobby stopped the server because the published Workshop mission requirements differ from the selected GitHub header.";
            return;
        }
        if (line.Contains("GC | Launch | acknowledged id=") &&
            line.Contains(" scenario=" + scenario + " addons=") &&
            Regex.Match(line, @" addons=(\d{1,4})\s*$") is { Success: true })
            Advance(Phase.Acknowledged);
        Match match;
        if ((match = started.Match(line)).Success)
        {
            var path = match.Groups[2].Value;
            if (Path.IsPathFullyQualified(path) && path.Length > 2 && path[1] == ':' &&
                Path.GetFileName(path).Equals("gc-launch.log", StringComparison.OrdinalIgnoreCase))
            {
                pid = match.Groups[1].Value;
                diagnostic = path;
            }
            Advance(Phase.Starting);
        }
        if (Regex.IsMatch(line, @"\bBACKEND\s*:\s*Server config loaded\."))
            Advance(Phase.CheckingMods);
        if (phase < Phase.ModsReady)
        {
            if ((match = download.Match(line)).Success)
                RecordMod(new(match.Groups[1].Value.Trim(), null));
            else if ((match = percent.Match(line)).Success)
                RecordMod(new(match.Groups[1].Value.Trim(), int.Parse(match.Groups[2].Value),
                    match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : null,
                    match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : null));
            else if (activeMod != null && (match = speed.Match(line)).Success)
                downloadSpeed = match.Groups[1].Value;
        }
        if (Regex.IsMatch(line, @"\bBACKEND\s*:\s*Required addons are ready to use\."))
            Advance(Phase.ModsReady);
        if (Regex.IsMatch(line, @"\bWORLD\s*:\s*Entities load '")) Advance(Phase.LoadingWorld);
        if (phase == Phase.LoadingWorld && Regex.IsMatch(line, @"\bPROFILING\s*:\s*Entities load took:"))
            Advance(Phase.WorldLoaded);
        if (Regex.IsMatch(line, @"\bDEFAULT\s*:\s*Entered online game state\.")) Advance(Phase.Online);
    }

    // Config and world events can repeat during the same launch.
    private void Advance(Phase next)
    {
        if (next > phase) phase = next;
        if (phase >= Phase.ModsReady) activeMod = downloadSpeed = null;
    }

    private void RecordMod(Mod mod)
    {
        Advance(Phase.Downloading);
        int index = mods.FindIndex(existing => existing.name == mod.name);
        if (index >= 0) mods[index] = mod;
        else if (mods.Count < 512) mods.Add(mod);
        else return;
        activeMod = mod.name;
        downloadSpeed = null;
    }

    private static StreamReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, true);

    internal sealed class Tail(string path) : IDisposable
    {
        private StreamReader? reader;
        private readonly char[] buffer = new char[8192];
        private readonly StringBuilder partial = new();
        public bool ReadLines(Action<string> observe)
        {
            if (reader is null && !File.Exists(path)) return false;
            reader ??= Open(path);
            for (int pass = 0; pass < 64; pass++)
            {
                int count = reader.Read(buffer, 0, buffer.Length);
                if (count == 0) return true;
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] is '\r' or '\n')
                    {
                        if (partial.Length > 0) observe(partial.ToString());
                        partial.Clear();
                    }
                    else if (partial.Length < 8193) partial.Append(buffer[i]);
                }
            }
            return false;
        }
        public void Dispose() => reader?.Dispose();
    }

    public void Dispose() { transcript.Dispose(); engine?.Dispose(); }
}
