using System.Reflection;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;

namespace GC.Web;

internal static class PrivateWebSettings
{
    // An enrolled IIS checkout has two interchangeable release slots. Older updaters
    // already set GC_WEB_CONFIG_PATH to this slot's protected launcher snapshot.
    private static DirectoryInfo? Checkout(string snapshot, DirectoryInfo slot)
    {
        var slots = slot.Parent;
        var artifacts = slots?.Parent;
        if (slot.Name is not ("blue" or "green") || slots?.Name != "iis" || artifacts?.Name != "artifacts" ||
            !File.Exists(Path.Combine(slot.FullName, ".launcher-slot")) ||
            !string.Equals(Path.GetFullPath(snapshot), Path.Combine(slot.FullName, "App_Data", "launcher.json"),
                StringComparison.OrdinalIgnoreCase)) return null;
        return artifacts.Parent;
    }

    private static void AddDefaults(ConfigurationManager configuration, string environment)
    {
        // Keep the operator file as the only editable website JSON. The host's
        // conventional JSON providers are optional and would otherwise add a second file.
        foreach (var source in configuration.Sources.OfType<JsonConfigurationSource>()
            .Where(source => source.Path == "appsettings.json" || source.Path == $"appsettings.{environment}.json").ToArray())
            configuration.Sources.Remove(source);

        var defaults = new Dictionary<string, string?>
        {
            ["Urls"] = "http://127.0.0.1:5080",
            ["Ingest:Enabled"] = "false",
            ["Logging:LogLevel:Default"] = "Information",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
            ["Logging:LogLevel:Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware"] = "Information",
            ["Steam:PublicOrigin"] = "https://new.globalconflicts.net",
            ["Patreon:CampaignId"] = "5074062",
            ["Patreon:PublicOrigin"] = "https://new.globalconflicts.net",
            ["AllowedHosts"] = "new.globalconflicts.net;localhost;127.0.0.1"
        };
        var guildId = typeof(PrivateWebSettings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == "DeploymentDiscordGuildId")?.Value;
        if (guildId is not null) defaults["Deployment:DiscordGuildId"] = guildId;
        configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = defaults });
    }

    internal static void Load(ConfigurationManager configuration, string environment, string? snapshot)
    {
        AddDefaults(configuration, environment);
        var root = snapshot is null ? null : Checkout(snapshot, new DirectoryInfo(AppContext.BaseDirectory));
        if (root is not null)
        {
            FileStream? stream;
            try { stream = File.OpenRead(Path.Combine(root.FullName, "appsettings.Local.json")); }
            catch (FileNotFoundException) { stream = null; }
            if (stream is not null)
            {
                using (stream)
                {
                    using var local = new ConfigurationManager();
                    local.AddJsonStream(stream);
                    using var saved = new ConfigurationManager();
                    saved.AddJsonFile(snapshot!, optional: false, reloadOnChange: false);
                    // The launcher provisions these values even when the operator's file is empty.
                    // Preserve its connection and storage defaults without reviving removed OAuth secrets.
                    foreach (var key in new[] { "ConnectionStrings:Gc", "Storage:DataDirectory",
                        "Storage:BackupDirectory", "Auth:KeysPath", "Maps:StoragePath", "Ingest:ArchivePath" })
                    {
                        var value = local[key];
                        if (string.IsNullOrWhiteSpace(value)) local[key] = saved[key];
                        else if (key != "ConnectionStrings:Gc") local[key] = Path.GetFullPath(value, root.FullName);
                    }
                    configuration.AddInMemoryCollection(local.AsEnumerable().Where(entry => entry.Value is not null));
                }
                return;
            }
        }
        configuration.AddJsonFile(snapshot ?? "appsettings.Local.json", optional: snapshot is null, reloadOnChange: false);
    }
}
