using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace NinjaVideo.Media;

/// <summary>
/// Zero-resident-RAM memory-mapped reader for cached 48 kHz stereo pcm_s16le audio.wav files.
/// </summary>
public sealed class AudioWaveReader : IDisposable
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long _dataOffset;
    private readonly long _dataByteLength;

    public int SampleRate { get; }
    public int Channels { get; }
    public int BitsPerSample { get; }
    public long TotalFrames { get; }

    private AudioWaveReader(
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor view,
        int sampleRate,
        int channels,
        int bitsPerSample,
        long dataOffset,
        long dataByteLength)
    {
        _mmf = mmf;
        _view = view;
        SampleRate = sampleRate;
        Channels = channels;
        BitsPerSample = bitsPerSample;
        _dataOffset = dataOffset;
        _dataByteLength = dataByteLength;

        int bytesPerFrame = Math.Max(1, channels * (bitsPerSample / 8));
        TotalFrames = dataByteLength / bytesPerFrame;
    }

    public static AudioWaveReader Open(string wavPath)
    {
        var fileInfo = new FileInfo(wavPath);
        if (!fileInfo.Exists || fileInfo.Length < 44)
            throw new InvalidDataException($"Invalid WAV cache file: '{wavPath}'.");

        long fileLen = fileInfo.Length;
        var mmf = MemoryMappedFile.CreateFromFile(wavPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        var view = mmf.CreateViewAccessor(0, fileLen, MemoryMappedFileAccess.Read);

        try
        {
            Span<byte> riff = stackalloc byte[12];
            ReadBytes(view, 0, riff);
            if (Encoding.ASCII.GetString(riff[0..4]) != "RIFF" ||
                Encoding.ASCII.GetString(riff[8..12]) != "WAVE")
            {
                throw new InvalidDataException("Not a valid RIFF/WAVE file.");
            }

            int sampleRate = 0;
            int channels = 0;
            int bitsPerSample = 0;
            long dataOffset = -1;
            long dataLen = 0;

            long pos = 12;
            Span<byte> chunkHdr = stackalloc byte[8];
            Span<byte> fmt = stackalloc byte[16];
            while (pos + 8 <= fileLen)
            {
                ReadBytes(view, pos, chunkHdr);
                string id = Encoding.ASCII.GetString(chunkHdr[0..4]);
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr[4..8]);
                long payloadPos = pos + 8;

                if (id == "fmt " && size >= 16 && payloadPos + 16 <= fileLen)
                {
                    ReadBytes(view, payloadPos, fmt);
                    ushort audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt[0..2]);
                    if (audioFormat != 1) // PCM
                        throw new InvalidDataException($"Unsupported WAV audio format {audioFormat} (expected PCM).");

                    channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..4]);
                    sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..8]);
                    bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..16]);
                }
                else if (id == "data")
                {
                    dataOffset = payloadPos;
                    dataLen = Math.Min(size, fileLen - payloadPos);
                    break;
                }

                pos = payloadPos + size + (size & 1);
            }

            if (sampleRate <= 0 || channels <= 0 || bitsPerSample != 16 || dataOffset < 0)
                throw new InvalidDataException("WAV file missing valid PCM fmt/data chunks.");

            return new AudioWaveReader(mmf, view, sampleRate, channels, bitsPerSample, dataOffset, dataLen);
        }
        catch
        {
            view.Dispose();
            mmf.Dispose();
            throw;
        }
    }

    public int ReadFramesInt16(long startFrame, Span<short> interleavedDst)
    {
        if (startFrame < 0 || startFrame >= TotalFrames || interleavedDst.IsEmpty)
            return 0;

        int requestedFrames = interleavedDst.Length / Channels;
        int framesAvailable = (int)Math.Min(requestedFrames, TotalFrames - startFrame);
        if (framesAvailable <= 0) return 0;

        long byteOffset = _dataOffset + startFrame * Channels * 2L;
        int sampleCount = framesAvailable * Channels;

        for (int i = 0; i < sampleCount; i++)
        {
            interleavedDst[i] = _view.ReadInt16(byteOffset + i * 2L);
        }
        return framesAvailable;
    }

    private static void ReadBytes(MemoryMappedViewAccessor view, long offset, Span<byte> dst)
    {
        for (int i = 0; i < dst.Length; i++)
            dst[i] = view.ReadByte(offset + i);
    }

    public void Dispose()
    {
        _view.Dispose();
        _mmf.Dispose();
    }
}
