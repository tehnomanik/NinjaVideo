using System.Text.Json;
using NinjaVideo.Core;

namespace NinjaVideo.Media;

public sealed record MissingOrChangedAsset(MediaAsset Asset, string Reason);

public sealed record CacheGcReport(
    int DeletedFolders,
    long ReclaimedBytes,
    int SkippedLockedFolders,
    int SkippedGraceFolders);

public sealed record RelinkValidationResult(
    bool IsValid,
    string Fingerprint,
    bool ExactFingerprintMatch,
    string? ErrorReason);

/// <summary>
/// Manages global fingerprint-keyed media caches, manifest-based GC with Windows lock tolerance,
/// temp directory cleanup, and asset relinking verification.
/// </summary>
public sealed class CacheManager
{
    public static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromDays(30);

    private readonly MediaCachePaths _cachePaths;

    public CacheManager(MediaCachePaths? cachePaths = null)
    {
        _cachePaths = cachePaths ?? new MediaCachePaths();
    }

    public void CleanupAllTempDirectories()
    {
        string cacheRoot = _cachePaths.AppPaths.CacheDir;
        if (!Directory.Exists(cacheRoot)) return;

        foreach (string assetDir in Directory.GetDirectories(cacheRoot))
        {
            string tmpDir = Path.Combine(assetDir, "tmp");
            if (!Directory.Exists(tmpDir)) continue;

            try
            {
                Directory.Delete(tmpDir, recursive: true);
            }
            catch
            {
                // Skip locked temp files safely (e.g., Windows share locks)
            }
        }
    }

    public void TouchCacheAccess(string cacheId)
    {
        try
        {
            string dir = _cachePaths.GetAssetCacheDir(cacheId);
            if (!Directory.Exists(dir)) return;
            string marker = Path.Combine(dir, ".last_access");
            File.WriteAllText(marker, DateTime.UtcNow.Ticks.ToString());
        }
        catch
        {
        }
    }

    public long ComputeTotalCacheBytes()
    {
        string cacheRoot = _cachePaths.AppPaths.CacheDir;
        if (!Directory.Exists(cacheRoot)) return 0;

        long total = 0;
        foreach (string file in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    public HashSet<string> GetManifestReferencedCacheIds()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string projectsDir = _cachePaths.AppPaths.ProjectsDir;
        if (!Directory.Exists(projectsDir)) return referenced;

        foreach (string manifestPath in Directory.GetFiles(projectsDir, "*.manifest"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
                if (!doc.RootElement.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in assetsEl.EnumerateArray())
                {
                    if (item.TryGetProperty("fingerprint", out var fpEl))
                    {
                        string? fp = fpEl.GetString();
                        if (!string.IsNullOrWhiteSpace(fp))
                            referenced.Add(AssetFingerprint.GetCacheId(fp));
                    }
                }
            }
            catch
            {
                // Corrupt manifest skipped safely
            }
        }
        return referenced;
    }

    public CacheGcReport CollectGarbage(
        IEnumerable<string> openProjectFingerprints,
        TimeSpan? gracePeriod = null,
        bool ignoreGracePeriod = false)
    {
        string cacheRoot = _cachePaths.AppPaths.CacheDir;
        if (!Directory.Exists(cacheRoot))
            return new CacheGcReport(0, 0, 0, 0);

        var keep = GetManifestReferencedCacheIds();
        foreach (string fp in openProjectFingerprints)
        {
            if (!string.IsNullOrWhiteSpace(fp))
                keep.Add(AssetFingerprint.GetCacheId(fp));
        }

        TimeSpan grace = gracePeriod ?? DefaultGracePeriod;
        DateTime now = DateTime.UtcNow;

        int deleted = 0;
        long reclaimed = 0;
        int skippedLocked = 0;
        int skippedGrace = 0;

        foreach (string dirPath in Directory.GetDirectories(cacheRoot))
        {
            string cacheId = Path.GetFileName(dirPath);
            if (keep.Contains(cacheId)) continue;

            if (!ignoreGracePeriod)
            {
                DateTime lastUsed = GetCacheLastAccessUtc(dirPath);
                if (now - lastUsed < grace)
                {
                    skippedGrace++;
                    continue;
                }
            }

            long folderSize = TryMeasureFolder(dirPath);
            if (TryDeleteDirectoryLockTolerant(dirPath))
            {
                deleted++;
                reclaimed += folderSize;
            }
            else
            {
                skippedLocked++;
            }
        }

        return new CacheGcReport(deleted, reclaimed, skippedLocked, skippedGrace);
    }

    public static IReadOnlyList<MissingOrChangedAsset> VerifyProjectAssets(TimelineDocument doc)
    {
        var issues = new List<MissingOrChangedAsset>();
        foreach (var asset in doc.Assets)
        {
            if (!File.Exists(asset.OriginalPath))
            {
                issues.Add(new MissingOrChangedAsset(asset, "File not found"));
                continue;
            }

            if (AssetFingerprint.TryComputeFingerprint(asset.OriginalPath, out string actualFp) &&
                !string.Equals(actualFp, asset.Fingerprint, StringComparison.Ordinal))
            {
                issues.Add(new MissingOrChangedAsset(asset, "File size or modification time changed"));
            }
        }
        return issues;
    }

    public static async Task<RelinkValidationResult> ValidateRelinkTargetAsync(
        MediaAsset missingAsset,
        string candidatePath,
        FfprobeService? ffprobe = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(candidatePath))
            return new RelinkValidationResult(false, string.Empty, false, "Selected file does not exist.");

        string fp = AssetFingerprint.ComputeFingerprint(candidatePath);
        if (string.Equals(fp, missingAsset.Fingerprint, StringComparison.Ordinal))
            return new RelinkValidationResult(true, fp, true, null);

        if (ffprobe is not null)
        {
            try
            {
                var probe = await ffprobe.ProbeAsync(candidatePath, missingAsset.Id, cancellationToken).ConfigureAwait(false);
                if (probe.Asset.Kind != missingAsset.Kind)
                    return new RelinkValidationResult(false, fp, false, $"Media kind mismatch (expected {missingAsset.Kind}, got {probe.Asset.Kind}).");

                if (missingAsset.Kind != MediaKind.Image &&
                    Math.Abs((probe.Asset.Duration - missingAsset.Duration).Seconds) > 0.5)
                {
                    return new RelinkValidationResult(false, fp, false, "Duration does not match original asset.");
                }
                return new RelinkValidationResult(true, fp, false, null);
            }
            catch (Exception ex)
            {
                return new RelinkValidationResult(false, fp, false, ex.Message);
            }
        }

        return new RelinkValidationResult(true, fp, false, null);
    }

    private static DateTime GetCacheLastAccessUtc(string dirPath)
    {
        try
        {
            string marker = Path.Combine(dirPath, ".last_access");
            if (File.Exists(marker) && long.TryParse(File.ReadAllText(marker).Trim(), out long ticks))
                return new DateTime(ticks, DateTimeKind.Utc);
            return Directory.GetLastWriteTimeUtc(dirPath);
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    private static long TryMeasureFolder(string dirPath)
    {
        long total = 0;
        try
        {
            foreach (string f in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static bool TryDeleteDirectoryLockTolerant(string dirPath)
    {
        try
        {
            foreach (string file in Directory.GetFiles(dirPath))
            {
                File.Delete(file);
            }
            foreach (string sub in Directory.GetDirectories(dirPath))
            {
                if (!TryDeleteDirectoryLockTolerant(sub))
                    return false;
            }
            Directory.Delete(dirPath, recursive: false);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
