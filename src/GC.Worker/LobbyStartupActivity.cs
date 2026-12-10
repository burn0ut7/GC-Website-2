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
    private readonly Dictionary<string,string> messages = new();
    private readonly List<string> order = new();
    private const string Name = @"[\p{L}\p{N}][\p{L}\p{N} ._'&()+:#/-]{0,95}";
    private static readonly Regex download = new(@"\bBACKEND\s*:\s*Addon Download started [0-9A-Fa-f]{16} - (" + Name + @")\s*$");
    private static readonly Regex percent = new(@"\bBACKEND\s*:\s*(" + Name + @"): \[[= >._-]*\]\s*(100|[1-9]?\d)%");
    private static readonly Regex speed = new(@"\bBACKEND\s*:\s*Download speed (\d+(?:\.\d+)? [KMG]?B/s)\s*$");
    private static readonly Regex update = new(@"\bBACKEND\s*:\s*Updating ([0-9A-Fa-f]{16}) from [\d.]{1,20} to [\d.]{1,20}\s*$");
    private static readonly Regex planned = new(@"\((\d{1,4}) addons including native dependencies\)");
    private static readonly Regex started = new(@"^Started Reforger PID (\d+)\. Launch diagnostics: (.+?gc-launch\.log)");
    private string? lastPublished;
    private string? updateState;
    private int? updatePercent;
    private static readonly Regex steamProgress = new(
        @"^Update state \(0x[0-9a-f]+\) (downloading|staging|committing|verifying update|validating|preallocating), progress: (100|[0-9]{1,2})(?:\.\d+)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public string? Failure { get; private set; }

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
        if (order.Count == 0 && updateState is null) return null;
        var json = JsonSerializer.Serialize(new {
            activity = order.Select(key => messages[key]),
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
        if (line.Trim() == "Published Workshop mission requirements differ from the selected header.")
        {
            Failure = "GC Lobby stopped the server because the published Workshop mission requirements differ from the selected GitHub header.";
            return;
        }
        if (line.Contains("GC | Launch | acknowledged id=") &&
            line.Contains(" scenario=" + scenario + " addons=") &&
            Regex.Match(line, @" addons=(\d{1,4})\s*$") is { Success: true } acknowledgement)
            Set("acknowledged", $"Mission acknowledged {acknowledgement.Groups[1].Value} mounted add-ons. Checking Workshop requirements.");
        var match = planned.Match(line);
        if (line.Contains("Proposed Workshop set for " + scenario) && match.Success)
            Set("plan", $"Workshop plan includes {match.Groups[1].Value} add-ons.");
        if ((match = started.Match(line)).Success)
        {
            var path = match.Groups[2].Value;
            if (Path.IsPathFullyQualified(path) && path.Length > 2 && path[1] == ':' &&
                Path.GetFileName(path).Equals("gc-launch.log", StringComparison.OrdinalIgnoreCase))
            {
                pid = match.Groups[1].Value;
                diagnostic = path;
            }
            Set("engine", "Reforger server process started.");
        }
        if (Regex.IsMatch(line, @"\bENGINE\s*:\s*(Creating engine\.|Initializing engine, version)")) Set("init", "Initializing the game engine.");
        if (Regex.IsMatch(line, @"\bNETWORK\s*:\s*Initializing networking\.")) Set("network", "Initializing networking.");
        if (Regex.IsMatch(line, @"\bBACKEND\s*:\s*Server config loaded\.")) Set("config", "Server configuration loaded.");
        if (Regex.IsMatch(line, @"\bNETWORK\s*:\s*Starting dedicated server")) Set("server", "Starting the dedicated server.");
        if ((match = download.Match(line)).Success)
        {
            var name = match.Groups[1].Value.Trim();
            if (!messages.ContainsKey("download/" + name)) Set("download/" + name, $"Downloading {name}.");
        }
        if ((match = update.Match(line)).Success)
            Set("update/" + match.Groups[1].Value, $"Updating add-on {match.Groups[1].Value}.");
        if ((match = percent.Match(line)).Success)
        {
            var name = match.Groups[1].Value.Trim();
            Set("download/" + name, $"Downloading {name} — {match.Groups[2].Value}%");
        }
        if ((match = speed.Match(line)).Success) Set("speed", $"Download speed: {match.Groups[1].Value}");
        if (Regex.IsMatch(line, @"\bBACKEND\s*:\s*Required addons are ready to use\."))
            Set("workshop", "Reforger reports the required add-ons are ready.");
        if (Regex.IsMatch(line, @"\bWORLD\s*:\s*Entities load '")) Set("world", "Loading the world.");
        if (Regex.IsMatch(line, @"\bDEFAULT\s*:\s*Entered online game state\.")) Set("online", "Server entered the online game state.");
    }

    private void Set(string key, string message)
    {
        if (!messages.ContainsKey(key))
        {
            if (order.Count == 64) { messages.Remove(order[0]); order.RemoveAt(0); }
            order.Add(key);
        }
        messages[key] = message;
    }

    private static StreamReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8, true);

    private sealed class Tail(string path) : IDisposable
    {
        private StreamReader? reader;
        private readonly char[] buffer = new char[8192];
        private readonly StringBuilder partial = new();
        public void ReadLines(Action<string> observe)
        {
            if (reader is null && !File.Exists(path)) return;
            reader ??= Open(path);
            for (int pass = 0; pass < 64; pass++)
            {
                int count = reader.Read(buffer, 0, buffer.Length);
                if (count == 0) break;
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
        }
        public void Dispose() => reader?.Dispose();
    }

    public void Dispose() { transcript.Dispose(); engine?.Dispose(); }
}
