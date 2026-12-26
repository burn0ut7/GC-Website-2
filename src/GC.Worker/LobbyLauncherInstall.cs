using System.Security.Cryptography;

namespace GC.Worker;

internal static class LobbyLauncherInstall
{
    internal const string Revision = "72d3727bd8d94cb5dfb3b009c1e07bb0163f6e3b";
    private const string Digest = "749CEC97E730ED9D6190A0CE78D8B37A2C76FE8E55A6581B1131C35852171C01";
    private const string CheckoutDigest = "177697FD907EC88772D138F1A5014020338B7AC9D63EF51AD397D7031CD11539";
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
        // Keep the host's FPS cap and five-second stats interval on both launch paths.
        const string originalCap = "'-maxFPS','60'";
        if (!script.Contains(originalCap, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected FPS argument in the pinned launcher.");
        script = script.Replace(originalCap, "'-maxFPS','120','-logStats','5000'");
        if (native) script = NativeBatch(script);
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
        const string scenarioLine="Set-Field $template.game scenarioId $scenario";
        if(!script.Contains(scenarioLine,StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected scenario block in native launcher.");
        return script.Replace(scenarioLine, """
            if ($assignment.profile) {
                $mode = $assignment.profile
                foreach ($blockedId in $mode.incompatible) {
                    if ($entries.Contains($blockedId)) { throw "Incompatible game mode addon $blockedId." }
                }
                if ($null -ne $mode.playerLimit) {
                    if ($mode.playerLimit -lt 1 -or $mode.playerLimit -gt 128) { throw 'Invalid profile player limit.' }
                    Set-Field $template.game maxPlayers ([int]$mode.playerLimit)
                }
                if ($null -ne $mode.disableThirdPerson) {
                    if (!$template.game.gameProperties) { Set-Field $template.game gameProperties ([pscustomobject]@{}) }
                    Set-Field $template.game.gameProperties disableThirdPerson ([bool]$mode.disableThirdPerson)
                }
            }
            Set-Field $template.game scenarioId $scenario
            """);
    }
}
