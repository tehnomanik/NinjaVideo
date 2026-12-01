using System.Buffers.Binary;

namespace NinjaVideo.Media;

public readonly record struct WaveformPeak(short Min, short Max);

/// <summary>
/// Binary waveform peak file writer/reader (magic "NVWV", 1000 buckets/sec @ 8000 Hz mono s16le).
/// </summary>
public sealed class WaveformReader : IDisposable
{
    public const uint Magic = 0x5657564E; // "NVWV" little-endian
    public const ushort FormatVersion = 1;
    public const uint DefaultSampleRate = 8000;
    public const uint DefaultBucketsPerSec = 1000;
    public const int HeaderSizeBytes = 22; // 4 + 2 + 4 + 4 + 8

    private readonly FileStream _stream;
    public uint SampleRate { get; }
    public uint BucketsPerSec { get; }
    public ulong BucketCount { get; }

    private WaveformReader(FileStream stream, uint sampleRate, uint bucketsPerSec, ulong bucketCount)
    {
        _stream = stream;
        SampleRate = sampleRate;
        BucketsPerSec = bucketsPerSec;
        BucketCount = bucketCount;
    }

    public static WaveformReader Open(string waveBinPath)
    {
        var fs = new FileStream(waveBinPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> hdr = stackalloc byte[HeaderSizeBytes];
            int read = fs.Read(hdr);
            if (read < HeaderSizeBytes)
                throw new InvalidDataException("Waveform file header truncated.");

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(hdr[4..6]);
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(hdr[6..10]);
            uint bucketsPerSec = BinaryPrimitives.ReadUInt32LittleEndian(hdr[10..14]);
            ulong bucketCount = BinaryPrimitives.ReadUInt64LittleEndian(hdr[14..22]);

            if (magic != Magic || version != FormatVersion)
                throw new InvalidDataException($"Invalid waveform header (magic=0x{magic:X8}, version={version}).");

            return new WaveformReader(fs, sampleRate, bucketsPerSec, bucketCount);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public WaveformPeak QueryRange(double startSeconds, double endSeconds)
    {
        if (BucketCount == 0) return new WaveformPeak(0, 0);

        long startIdx = Math.Clamp((long)Math.Floor(startSeconds * BucketsPerSec), 0, (long)BucketCount - 1);
        long endIdx = Math.Clamp((long)Math.Ceiling(endSeconds * BucketsPerSec), startIdx + 1, (long)BucketCount);

        const int maxBatchBuckets = 16384;
        byte[] buf = new byte[Math.Min(maxBatchBuckets, (int)Math.Min(endIdx - startIdx, maxBatchBuckets)) * 4];
        short min = short.MaxValue;
        short max = short.MinValue;
        bool any = false;

        long cursor = startIdx;
        _stream.Seek(HeaderSizeBytes + startIdx * 4L, SeekOrigin.Begin);

        while (cursor < endIdx)
        {
            int batch = (int)Math.Min(maxBatchBuckets, endIdx - cursor);
            int bytesRead = _stream.Read(buf, 0, batch * 4);
            int pairs = bytesRead / 4;
            if (pairs == 0) break;

            any = true;
            for (int i = 0; i < pairs; i++)
            {
                short lo = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(i * 4, 2));
                short hi = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(i * 4 + 2, 2));
                if (lo < min) min = lo;
                if (hi > max) max = hi;
            }
            cursor += pairs;
        }

        return any ? new WaveformPeak(min, max) : new WaveformPeak(0, 0);
    }

    public static void WriteFile(string outputPath, IReadOnlyList<WaveformPeak> peaks, uint sampleRate = DefaultSampleRate, uint bucketsPerSec = DefaultBucketsPerSec)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
        Span<byte> hdr = stackalloc byte[HeaderSizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[4..6], FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[6..10], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[10..14], bucketsPerSec);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr[14..22], (ulong)peaks.Count);
        fs.Write(hdr);

        byte[] buf = new byte[Math.Min(4096, Math.Max(1, peaks.Count)) * 4];
        int idx = 0;
        while (idx < peaks.Count)
        {
            int batch = Math.Min(buf.Length / 4, peaks.Count - idx);
            for (int i = 0; i < batch; i++)
            {
                var p = peaks[idx + i];
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 4, 2), p.Min);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 4 + 2, 2), p.Max);
            }
            fs.Write(buf, 0, batch * 4);
            idx += batch;
        }
        fs.Flush(flushToDisk: true);
    }

    public void Dispose() => _stream.Dispose();
}
