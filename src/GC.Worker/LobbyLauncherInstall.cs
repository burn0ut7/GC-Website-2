using System.Security.Cryptography;

namespace GC.Worker;

internal static class LobbyLauncherInstall
{
    internal const string Revision = "c7a256675d1c71bd33d9ee4db829929e88635392";
    private const string Digest = "E6C23ABA2B4F4D5BD12FF17CEB5EA498E2ACAE3B4CB8240AC87B8383D0ABEB14";
    private const string CheckoutDigest = "1DE3D29B7F6610E6401BCD9239064FD7CF4F7CD5ED299F764D5FA43B5CB1C9F1";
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
}
