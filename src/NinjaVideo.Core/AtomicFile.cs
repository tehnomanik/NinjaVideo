using System.Text;

namespace NinjaVideo.Core;

/// <summary>
/// Crash-safe atomic file writer: writes to a sibling temp file, fsyncs to disk,
/// and atomically replaces the target (with optional backup path).
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAllTextAtomic(string targetPath, string content, string? backupPath = null)
    {
        byte[] bytes = Utf8NoBom.GetBytes(content);
        WriteAllBytesAtomic(targetPath, bytes, backupPath);
    }

    public static void WriteAllBytesAtomic(string targetPath, ReadOnlySpan<byte> data, string? backupPath = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));

        string fullTarget = Path.GetFullPath(targetPath);
        string dir = Path.GetDirectoryName(fullTarget)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{fullTarget}'.");
        Directory.CreateDirectory(dir);

        string tmpPath = Path.Combine(dir, $"{Path.GetFileName(fullTarget)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(
                tmpPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                FileOptions.WriteThrough))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(fullTarget))
            {
                if (OperatingSystem.IsWindows())
                {
                    if (!string.IsNullOrWhiteSpace(backupPath))
                    {
                        string fullBackup = Path.GetFullPath(backupPath);
                        string? backupDir = Path.GetDirectoryName(fullBackup);
                        if (!string.IsNullOrEmpty(backupDir))
                            Directory.CreateDirectory(backupDir);

                        File.Replace(tmpPath, fullTarget, fullBackup, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Replace(tmpPath, fullTarget, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(backupPath))
                    {
                        byte[] existing = File.ReadAllBytes(fullTarget);
                        WriteAllBytesAtomic(backupPath, existing, backupPath: null);
                    }
                    File.Move(tmpPath, fullTarget, overwrite: true);
                }
            }
            else
            {
                File.Move(tmpPath, fullTarget, overwrite: true);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
                // Best-effort cleanup of temp file
            }
        }
    }
}
