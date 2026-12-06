using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using HDRInjector.Models;
using HDRInjector.Settings;

namespace HDRInjector.FileSource;

public enum HdrPngColorPrimaries : byte
{
    Unknown = 0,
    Bt709 = 1,
    Bt2020 = 9,
    DisplayP3 = 12,
}

public enum HdrPngTransfer : byte
{
    Unknown = 0,
    Linear = 8,
    Srgb = 13,
    Pq = 16,
    Hlg = 18,
}

public readonly record struct HdrPngMetadata(
    int Width,
    int Height,
    byte BitDepth,
    byte ColorType,
    byte InterlaceMethod,
    HdrPngColorPrimaries Primaries,
    HdrPngTransfer Transfer,
    bool FullRange,
    bool IsHdr);

/// <summary>
/// W3C PNG 3rd Edition 準拠の 16bit HDR PNG (cICP / mDCV / cLLI / iCCP) 読み書きコーデック。
/// </summary>
public static class HdrPngCodec
{
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static readonly int[] Adam7StartX = { 0, 4, 0, 2, 0, 1, 0 };
    private static readonly int[] Adam7StartY = { 0, 0, 4, 0, 2, 0, 1 };
    private static readonly int[] Adam7StepX = { 8, 8, 4, 4, 2, 2, 1 };
    private static readonly int[] Adam7StepY = { 8, 8, 8, 4, 4, 2, 2 };

    public static bool TryReadHdrMetadata(string filePath, out HdrPngMetadata metadata)
    {
        metadata = default;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryReadHdrMetadata(fs, out metadata);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryReadHdrMetadata(Stream stream, out HdrPngMetadata metadata)
    {
        metadata = default;
        Span<byte> sig = stackalloc byte[8];
        if (!TryReadExact(stream, sig) || !sig.SequenceEqual(PngSignature))
            return false;

        int width = 0, height = 0;
        byte bitDepth = 0, colorType = 0, interlace = 0;
        bool hasIhdr = false;
        bool hasCicp = false;
        HdrPngColorPrimaries primaries = HdrPngColorPrimaries.Unknown;
        HdrPngTransfer transfer = HdrPngTransfer.Unknown;
        bool fullRange = true;
        bool isHdr = false;

        Span<byte> header = stackalloc byte[8];
        while (TryReadExact(stream, header))
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(header[..4]);
            if (length < 0 || length > 64 * 1024 * 1024)
                return false;

            uint chunkType = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);
            if (chunkType == 0x49444154 || chunkType == 0x49454E44) // IDAT / IEND
                break;

            if (chunkType == 0x49484452 && length >= 13) // IHDR
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                width = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(0, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(4, 4));
                bitDepth = buf[8];
                colorType = buf[9];
                interlace = buf[12];
                hasIhdr = true;
                if (!SkipBytes(stream, 4)) return false; // CRC
                continue;
            }

            if (chunkType == 0x63494350 && length >= 4) // cICP
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                hasCicp = true;
                primaries = MapCicpPrimaries(buf[0]);
                transfer = MapCicpTransfer(buf[1]);
                byte matrix = buf[2];
                fullRange = buf[3] != 0;
                if (matrix == 0)
                {
                    if (transfer is HdrPngTransfer.Pq or HdrPngTransfer.Hlg or HdrPngTransfer.Linear)
                        isHdr = true;
                    else if (hasIhdr && bitDepth == 16 && primaries is HdrPngColorPrimaries.Bt2020 or HdrPngColorPrimaries.DisplayP3 && transfer == HdrPngTransfer.Srgb)
                        isHdr = true;
                }
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (chunkType == 0x69434350 && length > 4 && length <= 4 * 1024 * 1024) // iCCP
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                if (!hasCicp && TryDetectHdrFromIccp(buf, out var iccPrimaries, out var iccTransfer))
                {
                    primaries = iccPrimaries;
                    transfer = iccTransfer;
                    isHdr = true;
                }
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (!SkipBytes(stream, length + 4))
                return false;
        }

        if (!hasIhdr || width <= 0 || height <= 0)
            return false;

        metadata = new HdrPngMetadata(width, height, bitDepth, colorType, interlace, primaries, transfer, fullRange, isHdr);
        return true;
    }

    public static bool TryDecodeToFp16PipelineSrgb(
        string filePath,
        float sdrWhiteNits,
        out int width,
        out int height,
        out Half[] rgba16fPremul)
    {
        width = 0;
        height = 0;
        rgba16fPremul = Array.Empty<Half>();

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return TryDecodeToFp16PipelineSrgb(fs, sdrWhiteNits, out width, out height, out rgba16fPremul);
    }

    public static bool TryDecodeToFp16PipelineSrgb(
        Stream stream,
        float sdrWhiteNits,
        out int width,
        out int height,
        out Half[] rgba16fPremul)
    {
        width = 0;
        height = 0;
        rgba16fPremul = Array.Empty<Half>();

        Span<byte> sig = stackalloc byte[8];
        if (!TryReadExact(stream, sig) || !sig.SequenceEqual(PngSignature))
            return false;

        byte bitDepth = 0, colorType = 0, interlace = 0;
        bool hasIhdr = false;
        bool hasCicp = false;
        HdrPngColorPrimaries primaries = HdrPngColorPrimaries.Bt2020;
        HdrPngTransfer transfer = HdrPngTransfer.Pq;
        bool isHdr = false;
        byte[]? tRns = null;
        using var compressedIdat = new MemoryStream();

        Span<byte> header = stackalloc byte[8];
        while (TryReadExact(stream, header))
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(header[..4]);
            if (length < 0 || length > 256 * 1024 * 1024)
                return false;

            uint chunkType = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);
            if (chunkType == 0x49454E44) // IEND
                break;

            if (chunkType == 0x49484452 && length >= 13) // IHDR
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                width = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(0, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(4, 4));
                bitDepth = buf[8];
                colorType = buf[9];
                interlace = buf[12];
                hasIhdr = true;
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (chunkType == 0x63494350 && length >= 4) // cICP
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                hasCicp = true;
                primaries = MapCicpPrimaries(buf[0]);
                transfer = MapCicpTransfer(buf[1]);
                if (buf[2] == 0 && (transfer is HdrPngTransfer.Pq or HdrPngTransfer.Hlg or HdrPngTransfer.Linear
                    || (hasIhdr && bitDepth == 16 && primaries is HdrPngColorPrimaries.Bt2020 or HdrPngColorPrimaries.DisplayP3 && transfer == HdrPngTransfer.Srgb)))
                {
                    isHdr = true;
                }
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (chunkType == 0x69434350 && length > 4 && length <= 4 * 1024 * 1024) // iCCP
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                if (!hasCicp && TryDetectHdrFromIccp(buf, out var iccP, out var iccT))
                {
                    primaries = iccP;
                    transfer = iccT;
                    isHdr = true;
                }
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (chunkType == 0x74524E53 && length > 0 && length <= 64) // tRNS
            {
                tRns = new byte[length];
                if (!TryReadExact(stream, tRns)) return false;
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (chunkType == 0x49444154) // IDAT
            {
                byte[] buf = new byte[length];
                if (!TryReadExact(stream, buf)) return false;
                compressedIdat.Write(buf, 0, buf.Length);
                if (!SkipBytes(stream, 4)) return false;
                continue;
            }

            if (!SkipBytes(stream, length + 4))
                return false;
        }

        if (!hasIhdr || !isHdr || width <= 0 || height <= 0 || compressedIdat.Length == 0)
            return false;

        if (bitDepth != 8 && bitDepth != 16)
            return false;
        if (colorType is not (0 or 2 or 4 or 6))
            return false;

        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            4 => 2,
            6 => 4,
            _ => 0,
        };
        int bytesPerSample = bitDepth / 8;
        int bpp = channels * bytesPerSample;

        compressedIdat.Position = 0;
        byte[] rawPixels = new byte[width * height * bpp];

        using (var zlib = new ZLibStream(compressedIdat, CompressionMode.Decompress, leaveOpen: true))
        {
            if (interlace == 0)
            {
                if (!UnfilterScanlines(zlib, width, height, bpp, rawPixels, 0, 0, 1, 1, width))
                    return false;
            }
            else if (interlace == 1)
            {
                for (int pass = 0; pass < 7; pass++)
                {
                    int sx = Adam7StartX[pass], sy = Adam7StartY[pass];
                    int dx = Adam7StepX[pass], dy = Adam7StepY[pass];
                    if (sx >= width || sy >= height) continue;
                    int pw = (width - sx + dx - 1) / dx;
                    int ph = (height - sy + dy - 1) / dy;
                    if (pw <= 0 || ph <= 0) continue;

                    byte[] passBuf = new byte[pw * ph * bpp];
                    if (!UnfilterScanlines(zlib, pw, ph, bpp, passBuf, 0, 0, 1, 1, pw))
                        return false;

                    for (int py = 0; py < ph; py++)
                    {
                        int dstY = sy + py * dy;
                        for (int px = 0; px < pw; px++)
                        {
                            int dstX = sx + px * dx;
                            int srcOff = (py * pw + px) * bpp;
                            int dstOff = (dstY * width + dstX) * bpp;
                            Buffer.BlockCopy(passBuf, srcOff, rawPixels, dstOff, bpp);
                        }
                    }
                }
            }
            else
            {
                return false;
            }
        }

        float safeSdrWhiteNits = Math.Max(1.0f, sdrWhiteNits);
        rgba16fPremul = new Half[width * height * 4];
        Half[] dst = rgba16fPremul;
        int wLocal = width;
        int hLocal = height;

        bool hasTrnsKey = false;
        ushort trnsR = 0, trnsG = 0, trnsB = 0;
        if (colorType == 0 && tRns is { Length: >= 2 })
        {
            hasTrnsKey = true;
            trnsR = BinaryPrimitives.ReadUInt16BigEndian(tRns.AsSpan(0, 2));
        }
        else if (colorType == 2 && tRns is { Length: >= 6 })
        {
            hasTrnsKey = true;
            trnsR = BinaryPrimitives.ReadUInt16BigEndian(tRns.AsSpan(0, 2));
            trnsG = BinaryPrimitives.ReadUInt16BigEndian(tRns.AsSpan(2, 2));
            trnsB = BinaryPrimitives.ReadUInt16BigEndian(tRns.AsSpan(4, 2));
        }

        Parallel.For(0, hLocal, y =>
        {
            int rowSrc = y * wLocal * bpp;
            int rowDst = y * wLocal * 4;
            float invMax = bitDepth == 16 ? (1.0f / 65535.0f) : (1.0f / 255.0f);

            for (int x = 0; x < wLocal; x++)
            {
                int pOff = rowSrc + x * bpp;
                float rSignal, gSignal, bSignal, alpha = 1.0f;

                if (bitDepth == 16)
                {
                    if (colorType == 0)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff, 2));
                        rSignal = gSignal = bSignal = v * invMax;
                        if (hasTrnsKey && v == trnsR) alpha = 0.0f;
                    }
                    else if (colorType == 4)
                    {
                        ushort v = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff, 2));
                        ushort a = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff + 2, 2));
                        rSignal = gSignal = bSignal = v * invMax;
                        alpha = a * invMax;
                    }
                    else if (colorType == 2)
                    {
                        ushort r16 = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff, 2));
                        ushort g16 = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff + 2, 2));
                        ushort b16 = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff + 4, 2));
                        rSignal = r16 * invMax;
                        gSignal = g16 * invMax;
                        bSignal = b16 * invMax;
                        if (hasTrnsKey && r16 == trnsR && g16 == trnsG && b16 == trnsB) alpha = 0.0f;
                    }
                    else // colorType == 6
                    {
                        rSignal = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff, 2)) * invMax;
                        gSignal = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff + 2, 2)) * invMax;
                        bSignal = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff + 4, 2)) * invMax;
                        alpha = BinaryPrimitives.ReadUInt16BigEndian(rawPixels.AsSpan(pOff + 6, 2)) * invMax;
                    }
                }
                else
                {
                    if (colorType == 0)
                    {
                        byte v = rawPixels[pOff];
                        rSignal = gSignal = bSignal = v * invMax;
                        if (hasTrnsKey && v == trnsR) alpha = 0.0f;
                    }
                    else if (colorType == 4)
                    {
                        rSignal = gSignal = bSignal = rawPixels[pOff] * invMax;
                        alpha = rawPixels[pOff + 1] * invMax;
                    }
                    else if (colorType == 2)
                    {
                        byte r8 = rawPixels[pOff];
                        byte g8 = rawPixels[pOff + 1];
                        byte b8 = rawPixels[pOff + 2];
                        rSignal = r8 * invMax;
                        gSignal = g8 * invMax;
                        bSignal = b8 * invMax;
                        if (hasTrnsKey && r8 == trnsR && g8 == trnsG && b8 == trnsB) alpha = 0.0f;
                    }
                    else
                    {
                        rSignal = rawPixels[pOff] * invMax;
                        gSignal = rawPixels[pOff + 1] * invMax;
                        bSignal = rawPixels[pOff + 2] * invMax;
                        alpha = rawPixels[pOff + 3] * invMax;
                    }
                }

                float rLin, gLin, bLin;
                switch (transfer)
                {
                    case HdrPngTransfer.Pq:
                        rLin = HdrColorMath.PqToNits(rSignal) / safeSdrWhiteNits;
                        gLin = HdrColorMath.PqToNits(gSignal) / safeSdrWhiteNits;
                        bLin = HdrColorMath.PqToNits(bSignal) / safeSdrWhiteNits;
                        break;
                    case HdrPngTransfer.Hlg:
                        rLin = HdrColorMath.HlgToNits(rSignal) / safeSdrWhiteNits;
                        gLin = HdrColorMath.HlgToNits(gSignal) / safeSdrWhiteNits;
                        bLin = HdrColorMath.HlgToNits(bSignal) / safeSdrWhiteNits;
                        break;
                    case HdrPngTransfer.Linear:
                        rLin = rSignal;
                        gLin = gSignal;
                        bLin = bSignal;
                        break;
                    default: // sRGB wide-gamut
                        rLin = HdrColorMath.ExtendedSrgbDecode(rSignal);
                        gLin = HdrColorMath.ExtendedSrgbDecode(gSignal);
                        bLin = HdrColorMath.ExtendedSrgbDecode(bSignal);
                        break;
                }

                if (primaries == HdrPngColorPrimaries.Bt2020)
                {
                    (rLin, gLin, bLin) = HdrColorMath.Bt2020ToRec709(rLin, gLin, bLin);
                }
                else if (primaries == HdrPngColorPrimaries.DisplayP3)
                {
                    (rLin, gLin, bLin) = HdrColorMath.DisplayP3ToRec709(rLin, gLin, bLin);
                }

                float rSrgb = HdrColorMath.ExtendedSrgbEncode(rLin) * alpha;
                float gSrgb = HdrColorMath.ExtendedSrgbEncode(gLin) * alpha;
                float bSrgb = HdrColorMath.ExtendedSrgbEncode(bLin) * alpha;

                int dOff = rowDst + x * 4;
                dst[dOff + 0] = (Half)rSrgb;
                dst[dOff + 1] = (Half)gSrgb;
                dst[dOff + 2] = (Half)bSrgb;
                dst[dOff + 3] = (Half)alpha;
            }
        });

        return true;
    }

    public static unsafe void WriteHdrPngFromFp16(
        string outputPath,
        IntPtr dataPointer,
        int rowPitch,
        int width,
        int height,
        bool includeAlpha,
        float sdrWhiteScale,
        HdrOutputTransfer transfer,
        double masteringMaxNits = 1000.0,
        double masteringMinNits = 0.0001,
        CompressionLevel compressionLevel = CompressionLevel.Fastest)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));

        byte colorType = includeAlpha ? (byte)6 : (byte)2;
        int bpp = includeAlpha ? 8 : 6;
        int scanlineStride = 1 + width * bpp;
        byte[] rawFiltered = new byte[height * scanlineStride];

        double[] rowSums = new double[height];
        float[] rowMax = new float[height];
        float safeScale = Math.Max(0.01f, sdrWhiteScale);
        byte* basePtr = (byte*)dataPointer;

        Parallel.For(0, height, y =>
        {
            ushort* srcRow = (ushort*)(basePtr + y * rowPitch);
            int dstRowOff = y * scanlineStride;
            rawFiltered[dstRowOff] = 1; // Sub filter

            double sumLum = 0.0;
            float maxLum = 0.0f;

            byte prev0 = 0, prev1 = 0, prev2 = 0, prev3 = 0, prev4 = 0, prev5 = 0, prev6 = 0, prev7 = 0;

            for (int x = 0; x < width; x++)
            {
                int si = x * 4;
                float r = (float)BitConverter.UInt16BitsToHalf(srcRow[si + 0]);
                float g = (float)BitConverter.UInt16BitsToHalf(srcRow[si + 1]);
                float b = (float)BitConverter.UInt16BitsToHalf(srcRow[si + 2]);
                float a = Math.Clamp((float)BitConverter.UInt16BitsToHalf(srcRow[si + 3]), 0.0f, 1.0f);

                if (includeAlpha)
                {
                    if (a > 1e-6f)
                    {
                        float invA = 1.0f / a;
                        r *= invA;
                        g *= invA;
                        b *= invA;
                    }
                    else
                    {
                        r = g = b = 0.0f;
                    }
                }

                r = HdrColorMath.ExtendedSrgbDecode(r) * safeScale * HdrColorMath.ScRgbReferenceWhiteNits;
                g = HdrColorMath.ExtendedSrgbDecode(g) * safeScale * HdrColorMath.ScRgbReferenceWhiteNits;
                b = HdrColorMath.ExtendedSrgbDecode(b) * safeScale * HdrColorMath.ScRgbReferenceWhiteNits;

                var (r2020, g2020, b2020) = HdrColorMath.Rec709ToBt2020(r, g, b);
                r2020 = MathF.Max(0.0f, r2020);
                g2020 = MathF.Max(0.0f, g2020);
                b2020 = MathF.Max(0.0f, b2020);

                float lum = HdrColorMath.Bt2020Luminance(r2020, g2020, b2020);
                sumLum += lum;
                if (lum > maxLum) maxLum = lum;

                float er, eg, eb;
                if (transfer == HdrOutputTransfer.Pq)
                {
                    er = HdrColorMath.NitsToPq(r2020);
                    eg = HdrColorMath.NitsToPq(g2020);
                    eb = HdrColorMath.NitsToPq(b2020);
                }
                else
                {
                    er = HdrColorMath.NitsToHlg(r2020);
                    eg = HdrColorMath.NitsToHlg(g2020);
                    eb = HdrColorMath.NitsToHlg(b2020);
                }

                ushort r16 = (ushort)Math.Clamp(MathF.Round(er * 65535.0f), 0.0f, 65535.0f);
                ushort g16 = (ushort)Math.Clamp(MathF.Round(eg * 65535.0f), 0.0f, 65535.0f);
                ushort b16 = (ushort)Math.Clamp(MathF.Round(eb * 65535.0f), 0.0f, 65535.0f);

                byte c0 = (byte)(r16 >> 8);
                byte c1 = (byte)(r16 & 0xFF);
                byte c2 = (byte)(g16 >> 8);
                byte c3 = (byte)(g16 & 0xFF);
                byte c4 = (byte)(b16 >> 8);
                byte c5 = (byte)(b16 & 0xFF);

                int po = dstRowOff + 1 + x * bpp;
                rawFiltered[po + 0] = unchecked((byte)(c0 - prev0));
                rawFiltered[po + 1] = unchecked((byte)(c1 - prev1));
                rawFiltered[po + 2] = unchecked((byte)(c2 - prev2));
                rawFiltered[po + 3] = unchecked((byte)(c3 - prev3));
                rawFiltered[po + 4] = unchecked((byte)(c4 - prev4));
                rawFiltered[po + 5] = unchecked((byte)(c5 - prev5));
                prev0 = c0; prev1 = c1; prev2 = c2; prev3 = c3; prev4 = c4; prev5 = c5;

                if (includeAlpha)
                {
                    ushort a16 = (ushort)Math.Clamp(MathF.Round(a * 65535.0f), 0.0f, 65535.0f);
                    byte c6 = (byte)(a16 >> 8);
                    byte c7 = (byte)(a16 & 0xFF);
                    rawFiltered[po + 6] = unchecked((byte)(c6 - prev6));
                    rawFiltered[po + 7] = unchecked((byte)(c7 - prev7));
                    prev6 = c6; prev7 = c7;
                }
            }

            rowSums[y] = sumLum;
            rowMax[y] = maxLum;
        });

        double totalLum = 0.0;
        float maxCll = 0.0f;
        for (int y = 0; y < height; y++)
        {
            totalLum += rowSums[y];
            if (rowMax[y] > maxCll) maxCll = rowMax[y];
        }
        float maxFall = (float)(totalLum / Math.Max(1L, (long)width * height));

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, compressionLevel, leaveOpen: true))
        {
            zlib.Write(rawFiltered, 0, rawFiltered.Length);
        }
        byte[] idatData = compressed.ToArray();

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(PngSignature, 0, PngSignature.Length);

        // 1. IHDR
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 16;           // 16-bit per channel
        ihdr[9] = colorType;    // 2=RGB, 6=RGBA
        ihdr[10] = 0;           // deflate
        ihdr[11] = 0;           // adaptive filtering
        ihdr[12] = 0;           // non-interlaced
        WriteChunk(fs, "IHDR"u8, ihdr);

        // 2. cICP (BT.2020=9, PQ=16 or HLG=18, Identity RGB=0, FullRange=1)
        Span<byte> cicp = stackalloc byte[4];
        cicp[0] = 9;
        cicp[1] = transfer == HdrOutputTransfer.Pq ? (byte)16 : (byte)18;
        cicp[2] = 0;
        cicp[3] = 1;
        WriteChunk(fs, "cICP"u8, cicp);

        // 3. mDCV & cLLI (for PQ / HDR10)
        if (transfer == HdrOutputTransfer.Pq)
        {
            // W3C PNG 3rd Edition mDCV: R, G, B, W (unlike HEVC SEI's G, B, R, W)
            Span<byte> mdcv = stackalloc byte[24];
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[0..2], 35400);   // R x = 0.708
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[2..4], 14600);   // R y = 0.292
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[4..6], 8500);    // G x = 0.170
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[6..8], 39850);   // G y = 0.797
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[8..10], 6550);   // B x = 0.131
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[10..12], 2300);  // B y = 0.046
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[12..14], 15635); // W x = 0.3127
            BinaryPrimitives.WriteUInt16BigEndian(mdcv[14..16], 16450); // W y = 0.3290
            uint maxLumScaled = (uint)Math.Clamp(Math.Round(masteringMaxNits * 10000.0), 1.0, uint.MaxValue);
            uint minLumScaled = (uint)Math.Clamp(Math.Round(masteringMinNits * 10000.0), 0.0, uint.MaxValue);
            BinaryPrimitives.WriteUInt32BigEndian(mdcv[16..20], maxLumScaled);
            BinaryPrimitives.WriteUInt32BigEndian(mdcv[20..24], minLumScaled);
            WriteChunk(fs, "mDCV"u8, mdcv);

            // W3C PNG 3rd Edition cLLI: 0.0001 cd/m² units
            Span<byte> clli = stackalloc byte[8];
            uint cllScaled = (uint)Math.Clamp(Math.Round(maxCll * 10000.0), 0.0, uint.MaxValue);
            uint fallScaled = (uint)Math.Clamp(Math.Round(maxFall * 10000.0), 0.0, uint.MaxValue);
            BinaryPrimitives.WriteUInt32BigEndian(clli[0..4], cllScaled);
            BinaryPrimitives.WriteUInt32BigEndian(clli[4..8], fallScaled);
            WriteChunk(fs, "cLLI"u8, clli);
        }

        // 4. IDAT & IEND
        WriteChunk(fs, "IDAT"u8, idatData);
        WriteChunk(fs, "IEND"u8, ReadOnlySpan<byte>.Empty);
        fs.Flush();
    }

    private static bool TryDetectHdrFromIccp(byte[] chunkData, out HdrPngColorPrimaries primaries, out HdrPngTransfer transfer)
    {
        primaries = HdrPngColorPrimaries.Bt2020;
        transfer = HdrPngTransfer.Unknown;

        int nullIdx = Array.IndexOf(chunkData, (byte)0);
        if (nullIdx < 0 || nullIdx + 2 >= chunkData.Length)
            return false;

        string profileName = Encoding.Latin1.GetString(chunkData, 0, nullIdx);
        byte compressionMethod = chunkData[nullIdx + 1];
        if (compressionMethod != 0)
            return false;

        byte[] icc;
        try
        {
            using var ms = new MemoryStream(chunkData, nullIdx + 2, chunkData.Length - (nullIdx + 2));
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            zlib.CopyTo(outMs);
            icc = outMs.ToArray();
        }
        catch
        {
            return false;
        }

        // Check ICC v4.4 'cicp' tag first (header=128 bytes, tagCount=4 bytes, entries=12 bytes each).
        if (icc.Length >= 132)
        {
            uint tagCount = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(128, 4));
            if (tagCount <= 256 && icc.Length >= 132 + tagCount * 12)
            {
                for (int i = 0; i < tagCount; i++)
                {
                    int entryOff = 132 + i * 12;
                    uint sig = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(entryOff, 4));
                    if (sig == 0x63696370) // 'cicp'
                    {
                        uint dataOff = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(entryOff + 4, 4));
                        uint dataSize = BinaryPrimitives.ReadUInt32BigEndian(icc.AsSpan(entryOff + 8, 4));
                        if (dataSize >= 12 && dataOff + 12 <= icc.Length)
                        {
                            primaries = MapCicpPrimaries(icc[dataOff + 8]);
                            transfer = MapCicpTransfer(icc[dataOff + 9]);
                            if (transfer is HdrPngTransfer.Pq or HdrPngTransfer.Hlg or HdrPngTransfer.Linear)
                                return true;
                        }
                    }
                }
            }
        }

        // Fallback: inspect profile name + ASCII strings in ICC desc tag
        string ascii = Encoding.ASCII.GetString(icc);
        string combined = profileName + "\n" + ascii;
        if (combined.Contains("2084", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("2100_PQ", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("HDR10", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("_PQ", StringComparison.OrdinalIgnoreCase))
        {
            transfer = HdrPngTransfer.Pq;
        }
        else if (combined.Contains("HLG", StringComparison.OrdinalIgnoreCase)
              || combined.Contains("B67", StringComparison.OrdinalIgnoreCase))
        {
            transfer = HdrPngTransfer.Hlg;
        }
        else if (combined.Contains("scRGB", StringComparison.OrdinalIgnoreCase))
        {
            transfer = HdrPngTransfer.Linear;
            primaries = HdrPngColorPrimaries.Bt709;
            return true;
        }
        else
        {
            return false;
        }

        if (combined.Contains("P3", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("DCI", StringComparison.OrdinalIgnoreCase))
            primaries = HdrPngColorPrimaries.DisplayP3;
        else if (combined.Contains("709", StringComparison.OrdinalIgnoreCase)
              || combined.Contains("sRGB", StringComparison.OrdinalIgnoreCase))
            primaries = HdrPngColorPrimaries.Bt709;
        else
            primaries = HdrPngColorPrimaries.Bt2020;

        return true;
    }

    private static HdrPngColorPrimaries MapCicpPrimaries(byte code) => code switch
    {
        1 => HdrPngColorPrimaries.Bt709,
        9 => HdrPngColorPrimaries.Bt2020,
        12 => HdrPngColorPrimaries.DisplayP3,
        _ => HdrPngColorPrimaries.Bt2020,
    };

    private static HdrPngTransfer MapCicpTransfer(byte code) => code switch
    {
        8 => HdrPngTransfer.Linear,
        13 or 1 => HdrPngTransfer.Srgb,
        16 => HdrPngTransfer.Pq,
        18 => HdrPngTransfer.Hlg,
        _ => HdrPngTransfer.Unknown,
    };

    private static bool UnfilterScanlines(
        Stream zlibStream,
        int width,
        int height,
        int bpp,
        byte[] dst,
        int startX,
        int startY,
        int stepX,
        int stepY,
        int dstStridePixels)
    {
        int rowBytes = width * bpp;
        byte[] prevRow = new byte[rowBytes];
        byte[] curRow = new byte[rowBytes];
        Span<byte> filterByte = stackalloc byte[1];

        for (int y = 0; y < height; y++)
        {
            if (!TryReadExact(zlibStream, filterByte))
                return false;
            if (!TryReadExact(zlibStream, curRow))
                return false;

            byte filter = filterByte[0];
            switch (filter)
            {
                case 0:
                    break;
                case 1:
                    for (int i = bpp; i < rowBytes; i++)
                        curRow[i] = unchecked((byte)(curRow[i] + curRow[i - bpp]));
                    break;
                case 2:
                    for (int i = 0; i < rowBytes; i++)
                        curRow[i] = unchecked((byte)(curRow[i] + prevRow[i]));
                    break;
                case 3:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        int a = i >= bpp ? curRow[i - bpp] : 0;
                        int b = prevRow[i];
                        curRow[i] = unchecked((byte)(curRow[i] + ((a + b) >> 1)));
                    }
                    break;
                case 4:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        int a = i >= bpp ? curRow[i - bpp] : 0;
                        int b = prevRow[i];
                        int c = i >= bpp ? prevRow[i - bpp] : 0;
                        curRow[i] = unchecked((byte)(curRow[i] + Paeth(a, b, c)));
                    }
                    break;
                default:
                    return false;
            }

            Buffer.BlockCopy(curRow, 0, dst, y * rowBytes, rowBytes);
            Buffer.BlockCopy(curRow, 0, prevRow, 0, rowBytes);
        }

        return true;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read <= 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static bool SkipBytes(Stream stream, long count)
    {
        if (count <= 0) return true;
        if (stream.CanSeek)
        {
            long target = stream.Position + count;
            if (target > stream.Length) return false;
            stream.Position = target;
            return true;
        }

        byte[] scratch = new byte[Math.Min(8192, count)];
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(scratch.Length, remaining);
            int read = stream.Read(scratch, 0, toRead);
            if (read <= 0) return false;
            remaining -= read;
        }
        return true;
    }

    private static void WriteChunk(Stream fs, ReadOnlySpan<byte> type4, ReadOnlySpan<byte> payload)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, payload.Length);
        fs.Write(lenBuf);
        fs.Write(type4);
        if (!payload.IsEmpty)
            fs.Write(payload);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type4);
        crc = UpdateCrc32(crc, payload);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        fs.Write(crcBuf);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            table[n] = c;
        }
        return table;
    }
}
