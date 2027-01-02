using System.Security.Cryptography;

namespace GC.Worker;

internal static class LobbyLauncherInstall
{
    internal const string Revision = "96c72f33c92ab77bebfb7e5cb11ca2490f8559a4";
    private const string Digest = "F79A372E38B5AE1E9644EB909B9CC977D1BEC299B85C27B4CE04EA21CB49CEC1";
    private const string CheckoutDigest = "99F6282DBBD4B50587FAE95DA3B3AD53D63568A29D47F322FB309B7BFE359D5F";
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
        script = script.Replace(originalCap, "'-maxFPS','120'");
        if (native) script = NativeBatch(script);
        const string writeMods="Set-Field $template.game mods @($entries.Values)";
        if(!script.Contains(writeMods,StringComparison.Ordinal))throw new InvalidDataException("Unexpected launcher mod configuration.");
        script=script.Replace(writeMods,ServerBuildPlan+"\r\n"+writeMods,StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(directory, "mission.bat"), script, ct);
    }

    // Run after the pinned launcher's normal version clearing and compatibility selection.
    internal const string ServerBuildPlan = """
        if (!$Local -and $WorkerDirectory -and $assignment.serverBuild) {
            $gcPins = @{}
            foreach ($pin in $assignment.serverBuild.PSObject.Properties) {
                $gcPins[$pin.Name] = $pin.Value
            }
            if ($gcPins.Count) {
                $gcPending = [Collections.Generic.Stack[string]]::new()
                foreach ($rootId in $entries.Keys) { $gcPending.Push($rootId) }
                $gcSeen = @{}
                while ($gcPending.Count) {
                    $gcId = $gcPending.Pop()
                    if ($gcSeen.ContainsKey($gcId)) { continue }
                    $gcSeen[$gcId] = $true
                    $gcProject = $cached[$gcId]
                    if ($gcPins.ContainsKey($gcId)) {
                        $gcVersion = $gcPins[$gcId]
                        $gcError = "GC server build $gcVersion is missing or changed for $gcId. Check Server files before launching."
                        if (!$gcProject) { throw $gcError }
                        $gcDir = $gcProject.directory
                        $gcInfo = Get-Content -LiteralPath (Join-Path $gcDir 'ServerData.json') -Raw -Encoding UTF8 | ConvertFrom-Json
                        $gcMeta = (Get-Content -LiteralPath (Join-Path $gcDir 'meta') -Raw -Encoding UTF8 | ConvertFrom-Json).meta
                        $gcRev = $gcMeta.versions[$gcMeta.selectedRev]
                        if ($gcInfo.id -ne $gcId -or $gcMeta.id -ne $gcId -or $gcInfo.revision.changelog -cne 'GC server build' -or
                            $gcInfo.revision.version -cne $gcVersion -or $gcRev.version -cne $gcVersion -or
                            $gcInfo.revision.corrupted -or $gcRev.corrupted) { throw $gcError }
                        if (!$entries.Contains($gcId)) {
                            if ($gcId -in $omitted -or $gcId -eq '6B8E05204D634FA9') { throw "Unexpected custom dependency $gcId." }
                            $entries[$gcId] = [pscustomobject]@{modId=$gcId; name=$gcProject.name; required=$true}
                        }
                        Set-Field $entries[$gcId] version $gcVersion
                        Write-Host "GC custom build: $gcId pinned to $gcVersion"
                    }
                    foreach ($dependencyId in $gcProject.dependencies) { $gcPending.Push($dependencyId) }
                }
            }
        }
        """;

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
