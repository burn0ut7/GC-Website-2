using System.Security.Cryptography;

namespace GC.Worker;

internal static class LobbyLauncherInstall
{
    internal const string Revision = "c73aeefc371a508202ad5bc63bc44989cb12626e";
    private const string Digest = "237457BB541080114846497ADE653F12F386191CFCA208E2810A9535BCED35E3";
    private const string CheckoutDigest = "B2F2FAAF0A5B5775C55BC35E54CADD24E7C32F44FFD8CB9F1CD3CE6CE3F69F6D";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    internal static bool IsGameHost => Directory.Exists(Path.GetDirectoryName(LocalLobbyLauncher.Batch)) ||
        File.Exists(@"C:\steamCMD\steamapps\common\Arma Reforger Server\ArmaReforgerServer.exe");

    private static bool Verified(string path)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) is Digest or CheckoutDigest;
    }

    internal static async Task<bool> Ensure(string path, CancellationToken ct)
    {
        string? staging = null;
        try
        {
            if (Verified(path)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = await Client.GetByteArrayAsync($"https://raw.githubusercontent.com/burn0ut7/gc-lobby/{Revision}/external/Start-GCMission.bat", ct);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != Digest)
                throw new InvalidDataException("GC Lobby launcher download failed its SHA-256 check.");
            staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(staging, bytes, ct);
            // Another worker may have completed the same repair during the download.
            if (Verified(path)) return false;
            if (File.Exists(path)) File.Replace(staging, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            else
            {
                try { File.Move(staging, path); }
                catch (IOException) when (Verified(path)) { return false; }
            }
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
        {
            throw new InvalidDataException($"Could not install the verified GC Lobby launcher at {path}: {ex.Message}", ex);
        }
        finally { if (staging is not null && File.Exists(staging)) File.Delete(staging); }
    }

    // The pinned batch spawns a background "pause" on failure (including a replaced server).
    // The shared console already retains output. Leave the installed standalone batch intact.
    internal static async Task PrepareConsoleBatch(string path, string directory, CancellationToken ct, bool native = false)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (Convert.ToHexString(SHA256.HashData(bytes)) is not (Digest or CheckoutDigest))
            throw new InvalidDataException("GC Lobby launcher changed before desktop handoff.");
        const string pause = """start "" /b "%ComSpec%" /d /c pause <CON >CON 2>&1""";
        var script = System.Text.Encoding.UTF8.GetString(bytes).Replace(pause, "rem Shared console stays open.");
        // Apply the host's FPS cap to both GC and native mission launches.
        const string originalCap = "'-maxFPS','60'";
        if (!script.Contains(originalCap, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected FPS argument in the pinned launcher.");
        script = script.Replace(originalCap, "'-maxFPS','120'");
        if (native) script = NativeBatch(script);
        // GC headers and the host baseline can reintroduce mods omitted from the queue.
        const string baseline = "$baseline = @($entries.Keys)";
        if (!script.Contains(baseline, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected mod list in the pinned launcher.");
        script = script.Replace(baseline, $$"""
            $excludedAddon = '{{GC.Infrastructure.MissionSelection.UnavailableLaunchAddon}}'
            $entries.Remove($excludedAddon)
            $required = @($required | Where-Object { $_ -ne $excludedAddon })
            if ($versionPins) { $versionPins.Remove($excludedAddon) }
            # Confirm-InstalledMission reads the GitHub header again after startup.
            # Align this launch's copy with the plan, keeping the owner check intact.
            if ($metadata.githubOwner -and $metadata.ownerId -eq $metadata.githubOwner) {
                $metadata.requiredAddonIds = @($metadata.requiredAddonIds | Where-Object { $_ -ne $excludedAddon })
            }
            {{baseline}}
            """);
        await File.WriteAllTextAsync(Path.Combine(directory, "mission.bat"), script, ct);
    }

    // Adapt only the per-request copy of the hash-pinned launcher. Keep its profile
    // lock, host config, Steam update, stop handling and nonce-bound log checks.
    private static string NativeBatch(string script)
    {
        void ReplaceSection(string start, string end, string body)
        {
            int first = script.IndexOf(start, StringComparison.Ordinal);
            int last = first < 0 ? -1 : script.IndexOf(end, first, StringComparison.Ordinal);
            if (last < 0) throw new InvalidDataException("Unexpected launcher format for native missions.");
            script = script[..first] + body + "\r\n" + script[last..];
        }

        ReplaceSection("$metadata = $null", "if (!$Config) {", """
            $NativeScenario = $true
            $assignment = Get-Content -LiteralPath (Join-Path $WorkerDirectory 'assignment.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $scenario = $assignment.scenario
            if ($scenario -ne $Mission) { throw 'Scenario differs from the launch request.' }
            $resource = Get-Resource $scenario '.conf'
            $world = $assignment.world
            $coverage = 'Workshop roots and engine dependencies'
            $required = @(foreach ($id in $assignment.requiredAddonIds) { Get-AddonGuid $id })
            if ($assignment.briefingLaunchId) {
                $briefingLaunchId = [guid]::ParseExact($assignment.briefingLaunchId, 'D').ToString('D')
            }
            # Workshop headers need no loose project. When available, bind readiness
            # to the imported world as well as this launch's unique engine log.
            $marker = if ($world) { [regex]::Escape(($world -replace '^\{[0-9a-f]{16}\}', '')) } else { '\S' }
            $nativeReadyPattern = '(?is)WORLD +: Entities load [^\r\n]*?' + $marker +
                '.*?NETWORK +: Starting RPL server, listening on address .*?DEFAULT +: Entered online game state\.'
            """);
        // A native mission owns its mod list. The host's GC pack can change
        // game modes or conflict with third-party scripts.
        ReplaceSection("foreach ($entry in $template.game.mods)", "$baseline = @($entries.Keys)", "");
        return script;
    }
}
