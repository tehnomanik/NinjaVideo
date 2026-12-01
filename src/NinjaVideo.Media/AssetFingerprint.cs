using System.Security.Cryptography;
using System.Text;

namespace NinjaVideo.Media;

public static class AssetFingerprint
{
    public static string ComputeFingerprint(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException($"Media file not found: '{filePath}'.", filePath);

        return $"{info.Length}-{info.LastWriteTimeUtc.Ticks}";
    }

    public static bool TryComputeFingerprint(string filePath, out string fingerprint)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                fingerprint = string.Empty;
                return false;
            }
            fingerprint = $"{info.Length}-{info.LastWriteTimeUtc.Ticks}";
            return true;
        }
        catch
        {
            fingerprint = string.Empty;
            return false;
        }
    }

    public static string GetCacheId(string fingerprint)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }
}
