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
    internal static async Task PrepareConsoleBatch(string path, string directory, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (Convert.ToHexString(SHA256.HashData(bytes)) is not (Digest or CheckoutDigest))
            throw new InvalidDataException("GC Lobby launcher changed before desktop handoff.");
        const string pause = """start "" /b "%ComSpec%" /d /c pause <CON >CON 2>&1""";
        var script = System.Text.Encoding.UTF8.GetString(bytes).Replace(pause, "rem Shared console stays open.");
        await File.WriteAllTextAsync(Path.Combine(directory, "mission.bat"), script, ct);
    }
}
