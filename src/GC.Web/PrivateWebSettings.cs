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
            using var saved = new ConfigurationManager();
            saved.AddJsonFile(snapshot!, optional: false, reloadOnChange: false);
            using var settings = new ConfigurationManager();
            settings.AddJsonFile(Path.Combine(root.FullName, "appsettings.json"), optional: true, reloadOnChange: false);
            settings["Maintenance:DeployMarker"] = Path.Combine(root.FullName,"artifacts","maintenance-state","active");
            // Old slot snapshots may contain credentials. Only inherit launcher-provisioned fields.
            foreach (var key in new[] { "ConnectionStrings:Gc", "Storage:DataDirectory",
                "Storage:BackupDirectory", "Auth:KeysPath", "Maps:StoragePath", "Ingest:ArchivePath" })
            {
                var value = settings[key];
                if (string.IsNullOrWhiteSpace(value)) settings[key] = saved[key];
                else if (key != "ConnectionStrings:Gc") settings[key] = Path.GetFullPath(value, root.FullName);
            }
            configuration.AddInMemoryCollection(settings.AsEnumerable().Where(entry => entry.Value is not null));
            return;
        }

        // Previously enrolled standalone pools can still point to the old filename.
        if (string.Equals(Path.GetFileName(snapshot), "appsettings.Local.json", StringComparison.OrdinalIgnoreCase))
            snapshot = Path.Combine(Path.GetDirectoryName(snapshot!) ?? "", "appsettings.json");
        var file = snapshot ?? "appsettings.json";
        if (snapshot is null && File.Exists(Path.Combine(Environment.CurrentDirectory, "GC.Web.csproj")) &&
            AppContext.BaseDirectory.StartsWith(Path.Combine(Environment.CurrentDirectory, "artifacts", "build", "web", "bin") +
                Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            file = Path.Combine(Environment.CurrentDirectory, file);
        configuration.AddJsonFile(file, optional: snapshot is null, reloadOnChange: false);
    }
}
