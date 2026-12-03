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

public sealed record CachedAssetEntry(
    string CacheId,
    string DisplayName,
    string? OriginalPath,
    long TotalBytes,
    bool HasProxy,
    bool HasHeadProxy,
    bool HasAudioCache,
    bool HasWaveform,
    int ThumbCount,
    bool IsInCurrentProject,
    Guid? ProjectAssetId,
    DateTime LastAccessUtc);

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

    public void TouchCacheAccess(string cacheId, string? originalPath = null)
    {
        try
        {
            string dir = _cachePaths.GetAssetCacheDir(cacheId);
            if (!Directory.Exists(dir)) return;
            string marker = Path.Combine(dir, ".last_access");
            File.WriteAllText(marker, DateTime.UtcNow.Ticks.ToString());
            if (!string.IsNullOrWhiteSpace(originalPath))
            {
                string srcFile = Path.Combine(dir, ".source_path");
                File.WriteAllText(srcFile, originalPath);
            }
        }
        catch
        {
        }
    }

    public long GetAssetCacheBytes(string cacheId)
    {
        if (string.IsNullOrWhiteSpace(cacheId)) return 0;
        string dir = _cachePaths.GetAssetCacheDir(cacheId);
        return Directory.Exists(dir) ? TryMeasureFolder(dir) : 0;
    }

    public IReadOnlyList<CachedAssetEntry> EnumerateCachedAssets(TimelineDocument currentDoc)
    {
        string cacheRoot = _cachePaths.AppPaths.CacheDir;
        if (!Directory.Exists(cacheRoot))
            return Array.Empty<CachedAssetEntry>();

        var docAssetsByCacheId = new Dictionary<string, MediaAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in currentDoc.Assets)
        {
            if (!string.IsNullOrWhiteSpace(a.Fingerprint))
                docAssetsByCacheId[AssetFingerprint.GetCacheId(a.Fingerprint)] = a;
        }

        var entries = new List<CachedAssetEntry>();
        foreach (string dirPath in Directory.GetDirectories(cacheRoot))
        {
            string cacheId = Path.GetFileName(dirPath);
            if (string.Equals(cacheId, "tmp", StringComparison.OrdinalIgnoreCase)) continue;

            docAssetsByCacheId.TryGetValue(cacheId, out var projectAsset);
            string? recordedPath = TryReadSourcePath(dirPath);
            string? origPath = projectAsset?.OriginalPath ?? recordedPath;
            string displayName = !string.IsNullOrWhiteSpace(origPath)
                ? Path.GetFileName(origPath)
                : $"Cached ({(cacheId.Length > 12 ? cacheId[..12] : cacheId)}…)";

            bool hasProxy = File.Exists(_cachePaths.GetProxyPath(cacheId));
            bool hasHeadProxy = File.Exists(_cachePaths.GetHeadProxyPath(cacheId));
            bool hasAudio = File.Exists(_cachePaths.GetAudioCachePath(cacheId));
            bool hasWave = File.Exists(_cachePaths.GetWaveformPath(cacheId));
            string thumbsDir = _cachePaths.GetThumbsDir(cacheId);
            int thumbCount = 0;
            if (Directory.Exists(thumbsDir))
            {
                try { thumbCount = Directory.GetFiles(thumbsDir, "*.jpg").Length; } catch { }
            }

            long totalBytes = TryMeasureFolder(dirPath);
            if (totalBytes <= 0 && !hasProxy && !hasHeadProxy && !hasAudio && !hasWave && thumbCount == 0)
                continue;

            entries.Add(new CachedAssetEntry(
                CacheId: cacheId,
                DisplayName: displayName,
                OriginalPath: origPath,
                TotalBytes: totalBytes,
                HasProxy: hasProxy,
                HasHeadProxy: hasHeadProxy,
                HasAudioCache: hasAudio,
                HasWaveform: hasWave,
                ThumbCount: thumbCount,
                IsInCurrentProject: projectAsset is not null,
                ProjectAssetId: projectAsset?.Id,
                LastAccessUtc: GetCacheLastAccessUtc(dirPath)));
        }

        entries.Sort((a, b) =>
        {
            int projCmp = b.IsInCurrentProject.CompareTo(a.IsInCurrentProject);
            if (projCmp != 0) return projCmp;
            int bytesCmp = b.TotalBytes.CompareTo(a.TotalBytes);
            if (bytesCmp != 0) return bytesCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        });

        return entries;
    }

    public bool DeleteAssetCache(string cacheId, out long reclaimedBytes)
    {
        reclaimedBytes = 0;
        if (string.IsNullOrWhiteSpace(cacheId)) return false;

        string dirPath = _cachePaths.GetAssetCacheDir(cacheId);
        if (!Directory.Exists(dirPath)) return true;

        reclaimedBytes = TryMeasureFolder(dirPath);
        if (TryDeleteDirectoryLockTolerant(dirPath))
            return true;

        long remaining = TryMeasureFolder(dirPath);
        reclaimedBytes = Math.Max(0, reclaimedBytes - remaining);
        return !Directory.Exists(dirPath);
    }

    private static string? TryReadSourcePath(string dirPath)
    {
        try
        {
            string srcFile = Path.Combine(dirPath, ".source_path");
            if (!File.Exists(srcFile)) return null;
            string text = File.ReadAllText(srcFile).Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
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
