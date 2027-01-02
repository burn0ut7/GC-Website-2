using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GC.Web;

// The same allowlist drives the catalog, the manual ZIP and the installer stream.
internal sealed class ServerModCatalog(string profile, ILogger logger)
{
    internal sealed record Part([property: JsonIgnore] FileInfo Source, [property: JsonIgnore] byte[]? Content = null)
    {
        public string Name => Source.Name;
        public long Size => Content?.LongLength ?? Source.Length;
    }
    internal sealed record Mod(string Id, string Name, string Folder, string Version, string Key, Part[] Files,
        bool Core = false, bool ServerBuild = false);

    internal const string WorkshopId = "6B8E05204D634FA9";

    // Read the installed projects. ServerData.json can have an empty dependency
    // list even when the Workshop project references dozens of addons.
    internal static HashSet<string> ResolveCore(Func<string, string> readProject)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(WorkshopId);
        while (pending.TryPop(out var id))
        {
            if (id is "58D0FB3206B6F859" or "5614BBCCBB55ED1C" or "6566A2D70498DA6B" || !visited.Add(id)) continue;
            var project = readProject(id);
            var block = Regex.Match(project, @"(?m)^\s*Dependencies\s*\{([^{}]*)\}");
            if (!block.Success || !Regex.IsMatch(project, $@"(?im)^\s*GUID\s+""{id}"""))
                throw new InvalidDataException($"Invalid addon project {id}");
            // Some Workshop projects contain empty quoted placeholders.
            var dependencies = block.Groups[1].Value;
            const string entry = @"""([0-9a-fA-F]{16})?""";
            if (!string.IsNullOrWhiteSpace(Regex.Replace(dependencies, entry, "")))
                throw new InvalidDataException($"Invalid dependency list for {id}");
            foreach (Match match in Regex.Matches(dependencies, entry))
                if (match.Groups[1].Success) pending.Push(match.Groups[1].Value.ToUpperInvariant());
        }
        return visited;
    }

    private Mod[] WithCore(Mod[] mods)
    {
        if (snapshot != null && snapshot.Select(m => m.Key).SequenceEqual(mods.Select(m => m.Key))
            && snapshot.Any(m => m.Core)) return snapshot;
        var byId = mods.ToDictionary(m => m.Id);
        if (!byId.ContainsKey(WorkshopId)) return mods;
        try
        {
            var core = ResolveCore(id =>
            {
                if (!byId.TryGetValue(id, out var mod)) throw new InvalidDataException($"Missing addon {id}");
                var project = mod.Files.Single(f => f.Name.EndsWith(".gproj", StringComparison.OrdinalIgnoreCase));
                if (project.Size > 2 * 1024 * 1024) throw new InvalidDataException($"Oversized project {id}");
                return File.ReadAllText(project.Source.FullName);
            });
            return mods.Select(m => m with { Core = core.Contains(m.Id) }).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            logger.LogWarning(error, "GC Workshop pack unavailable. Keeping the full addon catalog available.");
            return mods;
        }
    }

    private static readonly EnumerationOptions Entries = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    private readonly DirectoryInfo root = new(Path.Combine(profile, "addons"));
    internal bool UsesStandardAddonFolder => string.Equals(root.FullName,
        @"C:\Users\Administrator\Documents\My Games\ArmaReforger\addons",StringComparison.OrdinalIgnoreCase);
    private readonly object gate = new();
    private Mod[]? snapshot;
    private long refreshAt;

    // Operator diagnostics only. Do not expose profile paths or file contents.
    internal string InspectAddon(string id)
    {
        try
        {
            var folders=root.GetDirectories("*_"+id,Entries);
            if(folders.Length!=1)return $"Folder count {folders.Length}";
            var folder=folders[0];
            if(!IsDirectory(folder))return "Invalid folder";
            var files=folder.GetFiles("*",Entries);
            foreach(var name in new[]{"ServerData.json","meta","addon.gproj","data.pak","resourceDatabase.rdb"})
            {
                var part=files.FirstOrDefault(f=>f.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
                if(part==null)return "Missing "+name;
                using var stream=part.OpenRead();
            }
            return Describe(folder)?.Version ?? "Metadata or manifest rejected";
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return e.GetType().Name;}
    }

    public Mod[]? List()
    {
        lock (gate)
        {
            if (Environment.TickCount64 < refreshAt) return snapshot;
            try
            {
                root.Refresh();
                snapshot = IsDirectory(root) ? WithCore(root.GetDirectories("*", Entries)
                    .Select(Describe).OfType<Mod>()
                    .GroupBy(mod => mod.Id).Where(group => group.Count() == 1).Select(group => group.First())
                    .OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToArray()) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not list server addons");
                snapshot = null;
            }
            refreshAt = Environment.TickCount64 + 15_000;
            return snapshot;
        }
    }

    // Recheck only the requested folder. A Workshop update invalidates the previous URL.
    public Mod? Find(string key)
    {
        if (key.Length != 64 || List()?.FirstOrDefault(mod => mod.Key == key) is not {} match) return null;
        var folder = new DirectoryInfo(Path.Combine(root.FullName, match.Folder));
        if (IsDirectory(folder.Parent!) && Describe(folder) is {} current && current.Key == key) return current;
        lock (gate) refreshAt = 0;
        return null;
    }

    private static bool IsDirectory(DirectoryInfo dir) => dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private Mod? Describe(DirectoryInfo folder)
    {
        if (!IsDirectory(folder) || !Regex.IsMatch(folder.Name, @"^.+_[0-9A-Fa-f]{16}\z")) return null;
        try
        {
            var id = folder.Name[^16..].ToUpperInvariant();
            var files = folder.GetFiles("*", Entries).ToDictionary(file => file.Name, StringComparer.OrdinalIgnoreCase);
            if (!files.TryGetValue("ServerData.json", out var info) || !files.TryGetValue("meta", out var metaFile)
                || info.Length > 4_194_304 || metaFile.Length > 4_194_304) return null;
            var serverData = JsonNode.Parse(File.ReadAllText(info.FullName));
            var document = JsonNode.Parse(File.ReadAllText(metaFile.FullName));
            var meta = document?["meta"];
            var version = (string?)serverData?["revision"]?["version"];
            var name = (string?)serverData?["name"];
            if (!id.Equals((string?)serverData?["id"], StringComparison.OrdinalIgnoreCase)
                || !id.Equals((string?)meta?["id"], StringComparison.OrdinalIgnoreCase)
                || (bool?)serverData?["revision"]?["corrupted"] == true
                || string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(version)
                || !Regex.IsMatch(version, @"^\d+(?:\.\d+){1,3}\z")
                || meta?["versions"] is not JsonArray versions || meta["selectedRev"] is not JsonValue selected
                || !selected.TryGetValue<int>(out var index) || index < 0 || index >= versions.Count
                || versions[index] is not {} revision || (string?)revision["version"] != version
                || (bool?)revision["corrupted"] == true || revision["package"]?["files"] is not JsonArray package) return null;

            var parts = new List<Part>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in package)
            {
                if (entry?["name"]?.GetValue<string>() is not {} fileName
                    || !Regex.IsMatch(fileName, @"^(?:data[0-9]*\.pak|resourceDatabase\.rdb|[^/\\:]+\.gproj|thumbnail\.(?:png|jpg))\z", RegexOptions.IgnoreCase)
                    || !names.Add(fileName) || !files.TryGetValue(fileName, out var file)
                    || file.Length <= 0 || file.Length != (long?)entry["size"] || (bool?)entry["isCorrupted"] == true
                    || (bool?)entry["isDownloaded"] == false
                    || !files.TryGetValue($"{fileName}_{version}_manifest.json", out var sidecar) || sidecar.Length <= 0) return null;
                // Dedicated servers can store absolute server paths. Clients use profile-relative paths.
                entry["filePath"] = $"$profile:../addons/{folder.Name}/{file.Name}";
                parts.Add(new(file));
                parts.Add(new(sidecar));
            }
            if (!names.Contains("data.pak") || !names.Contains("resourceDatabase.rdb")
                || !names.Any(file => file.EndsWith(".gproj", StringComparison.OrdinalIgnoreCase))) return null;

            // Send only the selected release. Publish its version metadata last on the client.
            versions.Clear();
            versions.Add(revision);
            meta["selectedRev"] = 0;
            parts.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            parts.Add(new(metaFile, JsonSerializer.SerializeToUtf8Bytes(document)));
            parts.Add(new(info));
            var stamp = new StringBuilder(folder.Name);
            foreach (var part in parts)
                stamp.Append('\0').Append(part.Name).Append('\0').Append(part.Size).Append('\0').Append(part.Source.LastWriteTimeUtc.Ticks);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
            return new(id, name, folder.Name, version, key, parts.ToArray(),
                ServerBuild: version.StartsWith("0.0.", StringComparison.Ordinal) &&
                    (string?)serverData?["revision"]?["changelog"]=="GC server build");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        {
            logger.LogWarning(error, "Skipping unreadable server addon {Folder}", folder.Name);
            return null;
        }
    }
}
