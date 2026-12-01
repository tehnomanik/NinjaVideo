using System.Numerics;
using System.Runtime.CompilerServices;
using NinjaVideo.Core;
using SkiaSharp;

namespace NinjaVideo.Compositing;

public static class TransitionEase
{
    /// <summary>
    /// Shared transition easing curve used identically by real-time preview and offline export.
    /// </summary>
    public static double Ease(double p, TransitionEasing easing = TransitionEasing.Linear)
    {
        double c = Math.Clamp(p, 0.0, 1.0);
        return easing == TransitionEasing.Smoothstep
            ? c * c * (3.0 - 2.0 * c)
            : c;
    }
}

/// <summary>
/// Pure, deterministic CPU pixel blender for transition types (Bgra8888 Premul).
/// Shared between preview compositing and deterministic export.
/// </summary>
public static unsafe class TransitionBlender
{
    public static void Blend(
        TransitionType type,
        SKBitmap frameA,
        SKBitmap frameB,
        SKBitmap target,
        double rawProgress,
        TransitionEasing easing = TransitionEasing.Linear)
    {
        if (frameA.Width != target.Width || frameA.Height != target.Height ||
            frameB.Width != target.Width || frameB.Height != target.Height)
        {
            throw new ArgumentException("Transition source and target bitmaps must have identical dimensions.");
        }

        int width = target.Width;
        int height = target.Height;
        if (width <= 0 || height <= 0) return;

        BlendPixels(
            type,
            (byte*)frameA.GetPixels(), frameA.RowBytes,
            (byte*)frameB.GetPixels(), frameB.RowBytes,
            (byte*)target.GetPixels(), target.RowBytes,
            width, height,
            rawProgress,
            easing);
    }

    public static void BlendPixels(
        TransitionType type,
        byte* baseA, int strideA,
        byte* baseB, int strideB,
        byte* baseDst, int strideDst,
        int width, int height,
        double rawProgress,
        TransitionEasing easing = TransitionEasing.Linear)
    {
        if (width <= 0 || height <= 0) return;

        double p = TransitionEase.Ease(rawProgress, easing);
        int rowBytes = width * 4;

        switch (type)
        {
            case TransitionType.CrossFade:
            {
                int wB = Math.Clamp((int)Math.Round(p * 256.0), 0, 256);
                int wA = 256 - wB;
                if (wB == 0)
                {
                    CopyBitmapRows(baseA, strideA, baseDst, strideDst, rowBytes, height);
                    return;
                }
                if (wA == 0)
                {
                    CopyBitmapRows(baseB, strideB, baseDst, strideDst, rowBytes, height);
                    return;
                }

                BlendCrossFadeRows(baseA, strideA, baseB, strideB, baseDst, strideDst, rowBytes, height, wA, wB);
                break;
            }

            case TransitionType.DipToBlack:
            {
                if (p < 0.5)
                {
                    int w = Math.Clamp((int)Math.Round((1.0 - p * 2.0) * 256.0), 0, 256);
                    if (w == 256)
                    {
                        CopyBitmapRows(baseA, strideA, baseDst, strideDst, rowBytes, height);
                        return;
                    }
                    ScaleRgb(baseA, strideA, baseDst, strideDst, width, height, w);
                }
                else
                {
                    int w = Math.Clamp((int)Math.Round(((p - 0.5) * 2.0) * 256.0), 0, 256);
                    if (w == 256)
                    {
                        CopyBitmapRows(baseB, strideB, baseDst, strideDst, rowBytes, height);
                        return;
                    }
                    ScaleRgb(baseB, strideB, baseDst, strideDst, width, height, w);
                }
                break;
            }

            case TransitionType.DipToWhite:
            {
                if (p < 0.5)
                {
                    int wWhite = Math.Clamp((int)Math.Round((p * 2.0) * 256.0), 0, 256);
                    if (wWhite == 0)
                    {
                        CopyBitmapRows(baseA, strideA, baseDst, strideDst, rowBytes, height);
                        return;
                    }
                    LerpToWhite(baseA, strideA, baseDst, strideDst, width, height, wWhite);
                }
                else
                {
                    int wB = Math.Clamp((int)Math.Round(((p - 0.5) * 2.0) * 256.0), 0, 256);
                    if (wB == 256)
                    {
                        CopyBitmapRows(baseB, strideB, baseDst, strideDst, rowBytes, height);
                        return;
                    }
                    LerpToWhite(baseB, strideB, baseDst, strideDst, width, height, 256 - wB);
                }
                break;
            }

            case TransitionType.WipeLeft:
            {
                int splitX = Math.Clamp((int)Math.Round(width * p), 0, width);
                int bBytes = splitX * 4;
                int aBytes = rowBytes - bBytes;
                for (int y = 0; y < height; y++)
                {
                    byte* rA = baseA + y * strideA;
                    byte* rB = baseB + y * strideB;
                    byte* rD = baseDst + y * strideDst;
                    if (bBytes > 0)
                        Buffer.MemoryCopy(rB, rD, bBytes, bBytes);
                    if (aBytes > 0)
                        Buffer.MemoryCopy(rA + bBytes, rD + bBytes, aBytes, aBytes);
                }
                break;
            }

            case TransitionType.WipeRight:
            {
                int bPixels = Math.Clamp((int)Math.Round(width * p), 0, width);
                int aBytes = (width - bPixels) * 4;
                int bBytes = bPixels * 4;
                for (int y = 0; y < height; y++)
                {
                    byte* rA = baseA + y * strideA;
                    byte* rB = baseB + y * strideB;
                    byte* rD = baseDst + y * strideDst;
                    if (aBytes > 0)
                        Buffer.MemoryCopy(rA, rD, aBytes, aBytes);
                    if (bBytes > 0)
                        Buffer.MemoryCopy(rB + aBytes, rD + aBytes, bBytes, bBytes);
                }
                break;
            }

            case TransitionType.WipeDown:
            {
                int bRows = Math.Clamp((int)Math.Round(height * p), 0, height);
                for (int y = 0; y < height; y++)
                {
                    byte* rSrc = y < bRows ? (baseB + y * strideB) : (baseA + y * strideA);
                    Buffer.MemoryCopy(rSrc, baseDst + y * strideDst, rowBytes, rowBytes);
                }
                break;
            }

            case TransitionType.WipeUp:
            {
                int bRows = Math.Clamp((int)Math.Round(height * p), 0, height);
                int aRows = height - bRows;
                for (int y = 0; y < height; y++)
                {
                    byte* rSrc = y >= aRows ? (baseB + y * strideB) : (baseA + y * strideA);
                    Buffer.MemoryCopy(rSrc, baseDst + y * strideDst, rowBytes, rowBytes);
                }
                break;
            }

            default:
                CopyBitmapRows(baseA, strideA, baseDst, strideDst, rowBytes, height);
                break;
        }
    }

    private static void CopyBitmapRows(byte* src, int strideSrc, byte* dst, int strideDst, int rowBytes, int height)
    {
        for (int y = 0; y < height; y++)
        {
            Buffer.MemoryCopy(src + y * strideSrc, dst + y * strideDst, rowBytes, rowBytes);
        }
    }

    private static void BlendCrossFadeRows(
        byte* baseA, int strideA,
        byte* baseB, int strideB,
        byte* baseDst, int strideDst,
        int rowBytes, int height,
        int wA, int wB)
    {
        if (Vector.IsHardwareAccelerated && rowBytes >= Vector<byte>.Count)
        {
            int vecSize = Vector<byte>.Count;
            var vwA = new Vector<ushort>((ushort)wA);
            var vwB = new Vector<ushort>((ushort)wB);

            // Contiguous fast path when strides match rowBytes (typical 540p/720p/1080p Skia bitmaps)
            if (strideA == rowBytes && strideB == rowBytes && strideDst == rowBytes)
            {
                int totalBytes = rowBytes * height;
                int i = 0;
                for (; i <= totalBytes - vecSize; i += vecSize)
                {
                    var vA = Unsafe.ReadUnaligned<Vector<byte>>(baseA + i);
                    var vB = Unsafe.ReadUnaligned<Vector<byte>>(baseB + i);
                    Vector.Widen(vA, out Vector<ushort> aLo, out Vector<ushort> aHi);
                    Vector.Widen(vB, out Vector<ushort> bLo, out Vector<ushort> bHi);
                    var rLo = Vector.ShiftRightLogical(aLo * vwA + bLo * vwB, 8);
                    var rHi = Vector.ShiftRightLogical(aHi * vwA + bHi * vwB, 8);
                    Unsafe.WriteUnaligned(baseDst + i, Vector.Narrow(rLo, rHi));
                }
                for (; i < totalBytes; i++)
                {
                    baseDst[i] = (byte)((baseA[i] * wA + baseB[i] * wB) >> 8);
                }
                return;
            }

            for (int y = 0; y < height; y++)
            {
                byte* rA = baseA + y * strideA;
                byte* rB = baseB + y * strideB;
                byte* rD = baseDst + y * strideDst;
                int i = 0;
                for (; i <= rowBytes - vecSize; i += vecSize)
                {
                    var vA = Unsafe.ReadUnaligned<Vector<byte>>(rA + i);
                    var vB = Unsafe.ReadUnaligned<Vector<byte>>(rB + i);
                    Vector.Widen(vA, out Vector<ushort> aLo, out Vector<ushort> aHi);
                    Vector.Widen(vB, out Vector<ushort> bLo, out Vector<ushort> bHi);
                    var rLo = Vector.ShiftRightLogical(aLo * vwA + bLo * vwB, 8);
                    var rHi = Vector.ShiftRightLogical(aHi * vwA + bHi * vwB, 8);
                    Unsafe.WriteUnaligned(rD + i, Vector.Narrow(rLo, rHi));
                }
                for (; i < rowBytes; i++)
                {
                    rD[i] = (byte)((rA[i] * wA + rB[i] * wB) >> 8);
                }
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            byte* rA = baseA + y * strideA;
            byte* rB = baseB + y * strideB;
            byte* rD = baseDst + y * strideDst;
            for (int i = 0; i < rowBytes; i++)
            {
                rD[i] = (byte)((rA[i] * wA + rB[i] * wB) >> 8);
            }
        }
    }

    private static void ScaleRgb(byte* src, int strideSrc, byte* dst, int strideDst, int width, int height, int weight)
    {
        int rowBytes = width * 4;
        if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian && rowBytes >= Vector<byte>.Count)
        {
            int vecSize = Vector<byte>.Count;
            var vw = new Vector<ushort>((ushort)weight);
            var alphaMask = Vector.AsVectorByte(new Vector<uint>(0xFF000000u));

            for (int y = 0; y < height; y++)
            {
                byte* rS = src + y * strideSrc;
                byte* rD = dst + y * strideDst;
                int i = 0;
                for (; i <= rowBytes - vecSize; i += vecSize)
                {
                    var vS = Unsafe.ReadUnaligned<Vector<byte>>(rS + i);
                    Vector.Widen(vS, out Vector<ushort> sLo, out Vector<ushort> sHi);
                    var rLo = Vector.ShiftRightLogical(sLo * vw, 8);
                    var rHi = Vector.ShiftRightLogical(sHi * vw, 8);
                    Unsafe.WriteUnaligned(rD + i, Vector.BitwiseOr(Vector.Narrow(rLo, rHi), alphaMask));
                }
                for (; i < rowBytes; i += 4)
                {
                    rD[i] = (byte)((rS[i] * weight) >> 8);
                    rD[i + 1] = (byte)((rS[i + 1] * weight) >> 8);
                    rD[i + 2] = (byte)((rS[i + 2] * weight) >> 8);
                    rD[i + 3] = 255;
                }
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            byte* rS = src + y * strideSrc;
            byte* rD = dst + y * strideDst;
            for (int x = 0; x < width; x++)
            {
                int o = x * 4;
                rD[o] = (byte)((rS[o] * weight) >> 8);
                rD[o + 1] = (byte)((rS[o + 1] * weight) >> 8);
                rD[o + 2] = (byte)((rS[o + 2] * weight) >> 8);
                rD[o + 3] = 255;
            }
        }
    }

    private static void LerpToWhite(byte* src, int strideSrc, byte* dst, int strideDst, int width, int height, int whiteWeight)
    {
        int srcWeight = 256 - whiteWeight;
        int whiteTerm = 255 * whiteWeight;
        int rowBytes = width * 4;
        if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian && rowBytes >= Vector<byte>.Count)
        {
            int vecSize = Vector<byte>.Count;
            var vwS = new Vector<ushort>((ushort)srcWeight);
            var vWhite = new Vector<ushort>((ushort)whiteTerm);
            var alphaMask = Vector.AsVectorByte(new Vector<uint>(0xFF000000u));

            for (int y = 0; y < height; y++)
            {
                byte* rS = src + y * strideSrc;
                byte* rD = dst + y * strideDst;
                int i = 0;
                for (; i <= rowBytes - vecSize; i += vecSize)
                {
                    var vS = Unsafe.ReadUnaligned<Vector<byte>>(rS + i);
                    Vector.Widen(vS, out Vector<ushort> sLo, out Vector<ushort> sHi);
                    var rLo = Vector.ShiftRightLogical(sLo * vwS + vWhite, 8);
                    var rHi = Vector.ShiftRightLogical(sHi * vwS + vWhite, 8);
                    Unsafe.WriteUnaligned(rD + i, Vector.BitwiseOr(Vector.Narrow(rLo, rHi), alphaMask));
                }
                for (; i < rowBytes; i += 4)
                {
                    rD[i] = (byte)((rS[i] * srcWeight + whiteTerm) >> 8);
                    rD[i + 1] = (byte)((rS[i + 1] * srcWeight + whiteTerm) >> 8);
                    rD[i + 2] = (byte)((rS[i + 2] * srcWeight + whiteTerm) >> 8);
                    rD[i + 3] = 255;
                }
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            byte* rS = src + y * strideSrc;
            byte* rD = dst + y * strideDst;
            for (int x = 0; x < width; x++)
            {
                int o = x * 4;
                rD[o] = (byte)((rS[o] * srcWeight + whiteTerm) >> 8);
                rD[o + 1] = (byte)((rS[o + 1] * srcWeight + whiteTerm) >> 8);
                rD[o + 2] = (byte)((rS[o + 2] * srcWeight + whiteTerm) >> 8);
                rD[o + 3] = 255;
            }
        }
    }
}
