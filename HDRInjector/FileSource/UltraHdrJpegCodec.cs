using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HDRInjector.Models;
using HDRInjector.Settings;

namespace HDRInjector.FileSource;

/// <summary>
/// Google Ultra HDR / ISO 21496-1 / Apple HDR Gain Map JPEG コーデック。
/// 16bit FP16 (extended sRGB) からの書き出しと、Gain Map を用いた HDR 復元読み込みを行う。
/// </summary>
public static class UltraHdrJpegCodec
{
    private static readonly byte[] XmpNamespaceBytes = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private static readonly byte[] Iso21496UrnBytes = Encoding.ASCII.GetBytes("urn:iso:std:iso:ts:21496:-1\0");
    private static readonly byte[] MpfIdentifierBytes = Encoding.ASCII.GetBytes("MPF\0");
    private static readonly byte[] IccIdentifierBytes = Encoding.ASCII.GetBytes("ICC_PROFILE\0");

    public sealed class GainMapMetadata
    {
        public bool IsMultichannel { get; set; }
        public bool BaseRenditionIsHdr { get; set; }
        public bool UseBaseColourSpace { get; set; } = true;
        public float[] GainMapMin { get; } = new float[3];
        public float[] GainMapMax { get; } = new float[3];
        public float[] Gamma { get; } = new float[] { 1.0f, 1.0f, 1.0f };
        public float[] OffsetSdr { get; } = new float[] { 1.0f / 64.0f, 1.0f / 64.0f, 1.0f / 64.0f };
        public float[] OffsetHdr { get; } = new float[] { 1.0f / 64.0f, 1.0f / 64.0f, 1.0f / 64.0f };
        public float BaseHdrHeadroom { get; set; }
        public float AlternateHdrHeadroom { get; set; } = 1.0f;

        public void SetUniform(float min, float max, float gamma, float offsetSdr, float offsetHdr)
        {
            for (int c = 0; c < 3; c++)
            {
                GainMapMin[c] = min;
                GainMapMax[c] = max;
                Gamma[c] = gamma;
                OffsetSdr[c] = offsetSdr;
                OffsetHdr[c] = offsetHdr;
            }
        }
    }

    public static unsafe void WriteUltraHdrJpegFromFp16(
        string filePath,
        IntPtr fp16Ptr,
        int rowPitch,
        int width,
        int height,
        float sdrWhiteScale,
        SdrToneMapOperator op,
        float sourcePeakNits,
        float exposureEv,
        int jpegQuality = 95,
        UltraHdrGainMapMode gainMapMode = UltraHdrGainMapMode.RgbColor)
    {
        byte[] bytes = EncodeUltraHdrJpegFromFp16(
            fp16Ptr, rowPitch, width, height, sdrWhiteScale, op, sourcePeakNits, exposureEv, jpegQuality, gainMapMode);

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllBytes(filePath, bytes);
    }

    public static unsafe byte[] EncodeUltraHdrJpegFromFp16(
        IntPtr fp16Ptr,
        int rowPitch,
        int width,
        int height,
        float sdrWhiteScale,
        SdrToneMapOperator op,
        float sourcePeakNits,
        float exposureEv,
        int jpegQuality = 95,
        UltraHdrGainMapMode gainMapMode = UltraHdrGainMapMode.RgbColor)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");

        bool isMultichannel = gainMapMode == UltraHdrGainMapMode.RgbColor;
        int channels = isMultichannel ? 3 : 1;
        float sdrWhiteNits = MathF.Max(1.0f, MathF.Max(0.01f, sdrWhiteScale) * HdrColorMath.ScRgbReferenceWhiteNits);
        int pixelCount = width * height;
        byte[] sdrBgr = new byte[pixelCount * 3];
        float[] logBoost = new float[pixelCount * channels];

        float[] rowMinR = new float[height], rowMinG = new float[height], rowMinB = new float[height];
        float[] rowMaxR = new float[height], rowMaxG = new float[height], rowMaxB = new float[height];
        byte* basePtr = (byte*)fp16Ptr;

        Parallel.For(0, height, y =>
        {
            ushort* srcRow = (ushort*)(basePtr + y * rowPitch);
            int bgrRowOff = y * width * 3;
            int logRowOff = y * width * channels;
            float min0 = float.PositiveInfinity, min1 = float.PositiveInfinity, min2 = float.PositiveInfinity;
            float max0 = float.NegativeInfinity, max1 = float.NegativeInfinity, max2 = float.NegativeInfinity;

            for (int x = 0; x < width; x++)
            {
                int si = x * 4;
                float r = (float)BitConverter.UInt16BitsToHalf(srcRow[si + 0]);
                float g = (float)BitConverter.UInt16BitsToHalf(srcRow[si + 1]);
                float b = (float)BitConverter.UInt16BitsToHalf(srcRow[si + 2]);
                float a = Math.Clamp((float)BitConverter.UInt16BitsToHalf(srcRow[si + 3]), 0.0f, 1.0f);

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

                float rLin = HdrColorMath.ExtendedSrgbDecode(float.IsFinite(r) ? r : 0.0f);
                float gLin = HdrColorMath.ExtendedSrgbDecode(float.IsFinite(g) ? g : 0.0f);
                float bLin = HdrColorMath.ExtendedSrgbDecode(float.IsFinite(b) ? b : 0.0f);

                var (sr, sg, sb) = HdrColorMath.ToneMapHdrLinearToSdrSrgb(
                    rLin, gLin, bLin, sdrWhiteNits, op, sourcePeakNits, exposureEv);

                byte qr = (byte)Math.Clamp((int)MathF.Round(sr * 255.0f), 0, 255);
                byte qg = (byte)Math.Clamp((int)MathF.Round(sg * 255.0f), 0, 255);
                byte qb = (byte)Math.Clamp((int)MathF.Round(sb * 255.0f), 0, 255);

                int bi = bgrRowOff + x * 3;
                sdrBgr[bi + 0] = qb;
                sdrBgr[bi + 1] = qg;
                sdrBgr[bi + 2] = qr;

                float sdrLinR = HdrColorMath.ExtendedSrgbDecode(qr / 255.0f);
                float sdrLinG = HdrColorMath.ExtendedSrgbDecode(qg / 255.0f);
                float sdrLinB = HdrColorMath.ExtendedSrgbDecode(qb / 255.0f);
                var (hr, hg, hb) = HdrColorMath.GamutCompressRec709(rLin, gLin, bLin);

                const float eps = 1.0f / 64.0f;
                if (isMultichannel)
                {
                    float lbR = MathF.Log2((Math.Clamp(hr, 0.0f, 125.0f) + eps) / (MathF.Max(0.0f, sdrLinR) + eps));
                    float lbG = MathF.Log2((Math.Clamp(hg, 0.0f, 125.0f) + eps) / (MathF.Max(0.0f, sdrLinG) + eps));
                    float lbB = MathF.Log2((Math.Clamp(hb, 0.0f, 125.0f) + eps) / (MathF.Max(0.0f, sdrLinB) + eps));

                    int li = logRowOff + x * 3;
                    logBoost[li + 0] = lbR;
                    logBoost[li + 1] = lbG;
                    logBoost[li + 2] = lbB;

                    if (lbR < min0) min0 = lbR; if (lbR > max0) max0 = lbR;
                    if (lbG < min1) min1 = lbG; if (lbG > max1) max1 = lbG;
                    if (lbB < min2) min2 = lbB; if (lbB > max2) max2 = lbB;
                }
                else
                {
                    float ySdr = MathF.Max(0.0f, HdrColorMath.Rec709Luminance(sdrLinR, sdrLinG, sdrLinB));
                    float yHdr = Math.Clamp(HdrColorMath.Rec709Luminance(hr, hg, hb), 0.0f, 125.0f);
                    float lb = MathF.Log2((yHdr + eps) / (ySdr + eps));
                    logBoost[logRowOff + x] = lb;
                    if (lb < min0) min0 = lb;
                    if (lb > max0) max0 = lb;
                }
            }

            rowMinR[y] = min0; rowMinG[y] = min1; rowMinB[y] = min2;
            rowMaxR[y] = max0; rowMaxG[y] = max1; rowMaxB[y] = max2;
        });

        float[] globalMin = { 0.0f, 0.0f, 0.0f };
        float[] globalMax = { 0.05f, 0.05f, 0.05f };
        for (int y = 0; y < height; y++)
        {
            if (rowMinR[y] < globalMin[0]) globalMin[0] = rowMinR[y];
            if (rowMaxR[y] > globalMax[0]) globalMax[0] = rowMaxR[y];
            if (isMultichannel)
            {
                if (rowMinG[y] < globalMin[1]) globalMin[1] = rowMinG[y];
                if (rowMaxG[y] > globalMax[1]) globalMax[1] = rowMaxG[y];
                if (rowMinB[y] < globalMin[2]) globalMin[2] = rowMinB[y];
                if (rowMaxB[y] > globalMax[2]) globalMax[2] = rowMaxB[y];
            }
        }

        for (int c = 0; c < channels; c++)
        {
            if (globalMax[c] - globalMin[c] < 0.01f)
                globalMax[c] = globalMin[c] + 0.05f;
        }
        if (!isMultichannel)
        {
            globalMin[1] = globalMin[2] = globalMin[0];
            globalMax[1] = globalMax[2] = globalMax[0];
        }

        float hdrCapacityMin = 0.0f;
        float hdrCapacityMax = MathF.Max(0.05f, MathF.Max(globalMax[0], MathF.Max(globalMax[1], globalMax[2])));

        byte[] baseJpegRaw = EncodeJpegBytes(width, height, PixelFormats.Bgr24, width * 3, sdrBgr, jpegQuality);
        byte[] gainMapJpegRaw;
        if (isMultichannel)
        {
            byte[] gainMapBgr = new byte[pixelCount * 3];
            float inv0 = 255.0f / (globalMax[0] - globalMin[0]);
            float inv1 = 255.0f / (globalMax[1] - globalMin[1]);
            float inv2 = 255.0f / (globalMax[2] - globalMin[2]);
            float min0 = globalMin[0], min1 = globalMin[1], min2 = globalMin[2];
            Parallel.For(0, height, y =>
            {
                int rowOff = y * width * 3;
                for (int x = 0; x < width; x++)
                {
                    int i = rowOff + x * 3;
                    gainMapBgr[i + 0] = (byte)Math.Clamp((int)MathF.Round((logBoost[i + 2] - min2) * inv2), 0, 255); // B
                    gainMapBgr[i + 1] = (byte)Math.Clamp((int)MathF.Round((logBoost[i + 1] - min1) * inv1), 0, 255); // G
                    gainMapBgr[i + 2] = (byte)Math.Clamp((int)MathF.Round((logBoost[i + 0] - min0) * inv0), 0, 255); // R
                }
            });
            gainMapJpegRaw = EncodeJpegBytes(width, height, PixelFormats.Bgr24, width * 3, gainMapBgr, Math.Clamp(jpegQuality, 85, 98));
        }
        else
        {
            byte[] gainMapGray = new byte[pixelCount];
            float invRange = 255.0f / (globalMax[0] - globalMin[0]);
            float min0 = globalMin[0];
            Parallel.For(0, height, y =>
            {
                int rowOff = y * width;
                for (int x = 0; x < width; x++)
                {
                    float norm = (logBoost[rowOff + x] - min0) * invRange;
                    gainMapGray[rowOff + x] = (byte)Math.Clamp((int)MathF.Round(norm), 0, 255);
                }
            });
            gainMapJpegRaw = EncodeJpegBytes(width, height, PixelFormats.Gray8, width, gainMapGray, Math.Clamp(jpegQuality - 5, 70, 95));
        }

        byte[] secondaryXmp = BuildXmpApp1Segment(BuildSecondaryHdrgmXmp(isMultichannel, globalMin, globalMax, hdrCapacityMin, hdrCapacityMax));
        byte[] secondaryIso = BuildIso21496App2Segment(isMultichannel, globalMin, globalMax, hdrCapacityMin, hdrCapacityMax);
        byte[] secondaryJpeg = InjectSegmentsAfterSoi(gainMapJpegRaw, skipApp0: false, secondaryXmp, secondaryIso);

        byte[] primaryXmp = BuildXmpApp1Segment(BuildPrimaryGContainerXmp(secondaryJpeg.Length));
        byte[] primaryIso = BuildIso21496VersionOnlyApp2Segment();
        byte[] finalPrimary = InjectPrimarySegmentsAndMpf(baseJpegRaw, primaryXmp, primaryIso, secondaryJpeg.Length);

        byte[] output = new byte[finalPrimary.Length + secondaryJpeg.Length];
        Buffer.BlockCopy(finalPrimary, 0, output, 0, finalPrimary.Length);
        Buffer.BlockCopy(secondaryJpeg, 0, output, finalPrimary.Length, secondaryJpeg.Length);
        return output;
    }

    public static bool TryDecodeToFp16PipelineSrgb(
        string filePath,
        out int width,
        out int height,
        out Half[] rgba16fPremul)
    {
        width = 0;
        height = 0;
        rgba16fPremul = Array.Empty<Half>();

        if (!File.Exists(filePath))
            return false;

        // Fast header scan so normal SDR JPEGs fall back without reading the whole file twice.
        if (!QuickHasUltraHdrIndicators(filePath))
            return false;

        byte[] fileBytes = File.ReadAllBytes(filePath);
        return TryDecodeToFp16PipelineSrgb(fileBytes, out width, out height, out rgba16fPremul);
    }

    public static bool TryDecodeToFp16PipelineSrgb(
        byte[] fileBytes,
        out int width,
        out int height,
        out Half[] rgba16fPremul)
    {
        width = 0;
        height = 0;
        rgba16fPremul = Array.Empty<Half>();

        if (fileBytes.Length < 16 || fileBytes[0] != 0xFF || fileBytes[1] != 0xD8)
            return false;

        if (!TryLocateSecondaryJpegAndMetadata(
                fileBytes,
                out int primaryLength,
                out int secondaryOffset,
                out int secondaryLength,
                out bool isDisplayP3Base,
                out GainMapMetadata? metadata))
        {
            return false;
        }

        if (metadata == null || secondaryOffset <= 0 || secondaryLength < 16 || secondaryOffset + secondaryLength > fileBytes.Length)
            return false;

        if (fileBytes[secondaryOffset] != 0xFF || fileBytes[secondaryOffset + 1] != 0xD8)
            return false;

        byte[] baseRgb24;
        int baseWidth, baseHeight;
        using (var baseStream = new MemoryStream(fileBytes, 0, primaryLength, writable: false))
        {
            if (!TryDecodeJpegToBgr24(baseStream, out baseWidth, out baseHeight, out baseRgb24))
                return false;
        }

        byte[] gmBgr24;
        int gmWidth, gmHeight;
        using (var gmStream = new MemoryStream(fileBytes, secondaryOffset, secondaryLength, writable: false))
        {
            if (!TryDecodeJpegToBgr24(gmStream, out gmWidth, out gmHeight, out gmBgr24))
                return false;
        }

        width = baseWidth;
        height = baseHeight;
        int wLocal = baseWidth;
        int hLocal = baseHeight;
        rgba16fPremul = new Half[wLocal * hLocal * 4];
        Half[] dst = rgba16fPremul;

        float weight = metadata.BaseRenditionIsHdr ? 0.0f : 1.0f;
        bool sameSize = (gmWidth == wLocal && gmHeight == hLocal);
        bool multichannel = metadata.IsMultichannel;
        bool convertP3 = isDisplayP3Base && metadata.UseBaseColourSpace;

        Parallel.For(0, hLocal, y =>
        {
            int dstRow = y * wLocal * 4;
            int baseRow = y * wLocal * 3;
            float gy = sameSize || hLocal <= 1 ? y : (y * (gmHeight - 1.0f)) / (hLocal - 1.0f);

            for (int x = 0; x < wLocal; x++)
            {
                int bi = baseRow + x * 3;
                float bSrgb = baseRgb24[bi + 0] / 255.0f;
                float gSrgb = baseRgb24[bi + 1] / 255.0f;
                float rSrgb = baseRgb24[bi + 2] / 255.0f;

                float rLin = HdrColorMath.ExtendedSrgbDecode(rSrgb);
                float gLin = HdrColorMath.ExtendedSrgbDecode(gSrgb);
                float bLin = HdrColorMath.ExtendedSrgbDecode(bSrgb);

                float gmR, gmG, gmB;
                if (sameSize)
                {
                    int gi = baseRow + x * 3;
                    gmB = gmBgr24[gi + 0] / 255.0f;
                    gmG = gmBgr24[gi + 1] / 255.0f;
                    gmR = gmBgr24[gi + 2] / 255.0f;
                }
                else
                {
                    float gx = wLocal <= 1 ? 0.0f : (x * (gmWidth - 1.0f)) / (wLocal - 1.0f);
                    SampleBilinearBgr24(gmBgr24, gmWidth, gmHeight, gx, gy, out gmR, out gmG, out gmB);
                }

                if (!multichannel)
                {
                    float luma = gmR;
                    gmG = luma;
                    gmB = luma;
                }

                float hdrR = ReconstructChannel(rLin, gmR, metadata, 0, weight);
                float hdrG = ReconstructChannel(gLin, gmG, metadata, 1, weight);
                float hdrB = ReconstructChannel(bLin, gmB, metadata, 2, weight);

                if (convertP3)
                    (hdrR, hdrG, hdrB) = HdrColorMath.DisplayP3ToRec709(hdrR, hdrG, hdrB);

                int di = dstRow + x * 4;
                dst[di + 0] = (Half)HdrColorMath.ExtendedSrgbEncode(hdrR);
                dst[di + 1] = (Half)HdrColorMath.ExtendedSrgbEncode(hdrG);
                dst[di + 2] = (Half)HdrColorMath.ExtendedSrgbEncode(hdrB);
                dst[di + 3] = (Half)1.0f;
            }
        });

        return true;
    }

    private static float ReconstructChannel(float sdrLin, float gmNorm, GainMapMetadata meta, int ch, float weight)
    {
        float gamma = MathF.Max(1e-4f, meta.Gamma[ch]);
        float decodedGm = MathF.Pow(Math.Clamp(gmNorm, 0.0f, 1.0f), 1.0f / gamma);
        float logBoost = meta.GainMapMin[ch] + (meta.GainMapMax[ch] - meta.GainMapMin[ch]) * decodedGm;
        float hdrLin = (sdrLin + meta.OffsetSdr[ch]) * MathF.Pow(2.0f, logBoost * weight) - meta.OffsetHdr[ch];
        return float.IsFinite(hdrLin) ? MathF.Max(0.0f, hdrLin) : 0.0f;
    }

    private static void SampleBilinearBgr24(
        byte[] buf,
        int w,
        int h,
        float fx,
        float fy,
        out float r,
        out float g,
        out float b)
    {
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, w - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, h - 1);
        int x1 = Math.Min(x0 + 1, w - 1);
        int y1 = Math.Min(y0 + 1, h - 1);
        float tx = fx - x0;
        float ty = fy - y0;

        int i00 = (y0 * w + x0) * 3;
        int i10 = (y0 * w + x1) * 3;
        int i01 = (y1 * w + x0) * 3;
        int i11 = (y1 * w + x1) * 3;

        float w00 = (1.0f - tx) * (1.0f - ty);
        float w10 = tx * (1.0f - ty);
        float w01 = (1.0f - tx) * ty;
        float w11 = tx * ty;

        const float inv255 = 1.0f / 255.0f;
        b = (buf[i00 + 0] * w00 + buf[i10 + 0] * w10 + buf[i01 + 0] * w01 + buf[i11 + 0] * w11) * inv255;
        g = (buf[i00 + 1] * w00 + buf[i10 + 1] * w10 + buf[i01 + 1] * w01 + buf[i11 + 1] * w11) * inv255;
        r = (buf[i00 + 2] * w00 + buf[i10 + 2] * w10 + buf[i01 + 2] * w01 + buf[i11 + 2] * w11) * inv255;
    }

    private static bool QuickHasUltraHdrIndicators(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> buf = stackalloc byte[Math.Min(256 * 1024, (int)Math.Min(fs.Length, int.MaxValue))];
            int read = fs.Read(buf);
            if (read < 16 || buf[0] != 0xFF || buf[1] != 0xD8)
                return false;

            int pos = 2;
            while (pos + 4 <= read)
            {
                if (buf[pos] != 0xFF)
                    break;
                while (pos < read && buf[pos] == 0xFF)
                    pos++;
                if (pos >= read)
                    break;

                byte marker = buf[pos++];
                if (marker == 0xDA || marker == 0xD9) // SOS / EOI
                    break;
                if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
                    continue;
                if (pos + 2 > read)
                    break;

                int segLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos, 2));
                if (segLen < 2 || pos + segLen > read)
                    break;

                var payload = buf.Slice(pos + 2, segLen - 2);
                if (marker == 0xE2 && payload.Length >= MpfIdentifierBytes.Length && payload[..4].SequenceEqual(MpfIdentifierBytes))
                    return true;
                if (marker == 0xE1 && payload.Length > XmpNamespaceBytes.Length && payload[..XmpNamespaceBytes.Length].SequenceEqual(XmpNamespaceBytes))
                {
                    string xmp = Encoding.UTF8.GetString(payload[XmpNamespaceBytes.Length..]);
                    if (xmp.Contains("GainMap", StringComparison.OrdinalIgnoreCase)
                        || xmp.Contains("hdrgm", StringComparison.OrdinalIgnoreCase)
                        || xmp.Contains("HDRGainMap", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                pos += segLen;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLocateSecondaryJpegAndMetadata(
        byte[] fileBytes,
        out int primaryLength,
        out int secondaryOffset,
        out int secondaryLength,
        out bool isDisplayP3Base,
        out GainMapMetadata? metadata)
    {
        primaryLength = fileBytes.Length;
        secondaryOffset = -1;
        secondaryLength = 0;
        isDisplayP3Base = false;
        metadata = null;

        int mpfSecondaryOffset = -1;
        int mpfSecondarySize = -1;
        int gcontainerGainMapLength = -1;
        GainMapMetadata? primaryXmpMeta = null;
        var iccChunks = new SortedDictionary<int, byte[]>();

        int pos = 2;
        while (pos + 4 <= fileBytes.Length)
        {
            if (fileBytes[pos] != 0xFF)
                break;
            while (pos < fileBytes.Length && fileBytes[pos] == 0xFF)
                pos++;
            if (pos >= fileBytes.Length)
                break;

            byte marker = fileBytes[pos++];
            if (marker == 0xDA || marker == 0xD9)
                break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
                continue;
            if (pos + 2 > fileBytes.Length)
                break;

            int segLen = BinaryPrimitives.ReadUInt16BigEndian(fileBytes.AsSpan(pos, 2));
            if (segLen < 2 || pos + segLen > fileBytes.Length)
                break;

            var payload = fileBytes.AsSpan(pos + 2, segLen - 2);
            if (marker == 0xE2 && payload.Length > 12 && payload[..4].SequenceEqual(MpfIdentifierBytes))
            {
                if (TryParseMpfSecondaryEntry(payload, pos + 2, out int off, out int sz))
                {
                    mpfSecondaryOffset = off;
                    mpfSecondarySize = sz;
                }
            }
            else if (marker == 0xE2 && payload.Length > IccIdentifierBytes.Length + 2 && payload[..IccIdentifierBytes.Length].SequenceEqual(IccIdentifierBytes))
            {
                int seqNo = payload[IccIdentifierBytes.Length];
                iccChunks[seqNo] = payload[(IccIdentifierBytes.Length + 2)..].ToArray();
            }
            else if (marker == 0xE1 && payload.Length > XmpNamespaceBytes.Length && payload[..XmpNamespaceBytes.Length].SequenceEqual(XmpNamespaceBytes))
            {
                string xmp = Encoding.UTF8.GetString(payload[XmpNamespaceBytes.Length..]);
                if (gcontainerGainMapLength <= 0 && TryParseGContainerGainMapLength(xmp, out int gcLen))
                    gcontainerGainMapLength = gcLen;
                if (primaryXmpMeta == null && TryParseXmpMetadata(xmp, out var parsedPrimaryXmp))
                    primaryXmpMeta = parsedPrimaryXmp;
            }
            else if (marker == 0xE1 && payload.Length > 6 && primaryXmpMeta == null)
            {
                // Some Apple JPEGs store HDRGainMap metadata in MakerNote / XMP variants; check standard XMP too.
                if (Encoding.Latin1.GetString(payload[..Math.Min(payload.Length, 32)]).Contains("xap", StringComparison.OrdinalIgnoreCase))
                {
                    string xmp = Encoding.UTF8.GetString(payload);
                    if (TryParseXmpMetadata(xmp, out var parsedFallback))
                        primaryXmpMeta = parsedFallback;
                }
            }

            pos += segLen;
        }

        if (iccChunks.Count > 0)
        {
            using var iccMs = new MemoryStream();
            foreach (var kv in iccChunks)
                iccMs.Write(kv.Value, 0, kv.Value.Length);
            string iccText = Encoding.ASCII.GetString(iccMs.ToArray());
            isDisplayP3Base = iccText.Contains("Display P3", StringComparison.OrdinalIgnoreCase)
                           || iccText.Contains("DCI-P3", StringComparison.OrdinalIgnoreCase)
                           || iccText.Contains("Apple P3", StringComparison.OrdinalIgnoreCase);
        }

        // Priority 1: MPF offset & size
        if (mpfSecondaryOffset > 0 && mpfSecondarySize > 16
            && mpfSecondaryOffset + mpfSecondarySize <= fileBytes.Length
            && fileBytes[mpfSecondaryOffset] == 0xFF && fileBytes[mpfSecondaryOffset + 1] == 0xD8)
        {
            secondaryOffset = mpfSecondaryOffset;
            secondaryLength = mpfSecondarySize;
            primaryLength = mpfSecondaryOffset;
        }
        // Priority 2: GContainer Item:Length from end of file
        else if (gcontainerGainMapLength > 16 && gcontainerGainMapLength < fileBytes.Length)
        {
            int candidateOffset = fileBytes.Length - gcontainerGainMapLength;
            if (fileBytes[candidateOffset] == 0xFF && fileBytes[candidateOffset + 1] == 0xD8)
            {
                secondaryOffset = candidateOffset;
                secondaryLength = gcontainerGainMapLength;
                primaryLength = candidateOffset;
            }
        }

        // Priority 3: Scan for JPEG EOI (FF D9) followed by second SOI (FF D8 FF)
        if (secondaryOffset < 0)
        {
            for (int i = pos; i + 4 < fileBytes.Length; i++)
            {
                if (fileBytes[i] == 0xFF && fileBytes[i + 1] == 0xD9 && fileBytes[i + 2] == 0xFF && fileBytes[i + 3] == 0xD8 && fileBytes[i + 4] == 0xFF)
                {
                    primaryLength = i + 2;
                    secondaryOffset = i + 2;
                    secondaryLength = fileBytes.Length - secondaryOffset;
                    break;
                }
            }
        }

        if (secondaryOffset < 0 || secondaryLength < 16)
            return false;

        // Parse secondary JPEG segments: ISO 21496-1 first, then hdrgm / Apple XMP.
        GainMapMetadata? secIsoMeta = null;
        GainMapMetadata? secXmpMeta = null;
        int sPos = secondaryOffset + 2;
        int sEnd = secondaryOffset + secondaryLength;
        while (sPos + 4 <= sEnd)
        {
            if (fileBytes[sPos] != 0xFF)
                break;
            while (sPos < sEnd && fileBytes[sPos] == 0xFF)
                sPos++;
            if (sPos >= sEnd)
                break;

            byte marker = fileBytes[sPos++];
            if (marker == 0xDA || marker == 0xD9)
                break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
                continue;
            if (sPos + 2 > sEnd)
                break;

            int segLen = BinaryPrimitives.ReadUInt16BigEndian(fileBytes.AsSpan(sPos, 2));
            if (segLen < 2 || sPos + segLen > sEnd)
                break;

            var payload = fileBytes.AsSpan(sPos + 2, segLen - 2);
            if (marker == 0xE2 && payload.Length > Iso21496UrnBytes.Length && payload[..Iso21496UrnBytes.Length].SequenceEqual(Iso21496UrnBytes))
            {
                if (TryParseIso21496Payload(payload[Iso21496UrnBytes.Length..], out var parsedIso))
                    secIsoMeta = parsedIso;
            }
            else if (marker == 0xE1 && payload.Length > XmpNamespaceBytes.Length && payload[..XmpNamespaceBytes.Length].SequenceEqual(XmpNamespaceBytes))
            {
                string xmp = Encoding.UTF8.GetString(payload[XmpNamespaceBytes.Length..]);
                if (TryParseXmpMetadata(xmp, out var parsedXmp))
                    secXmpMeta = parsedXmp;
            }

            sPos += segLen;
        }

        metadata = secIsoMeta ?? secXmpMeta ?? primaryXmpMeta;
        return metadata != null;
    }

    private static bool TryParseMpfSecondaryEntry(
        ReadOnlySpan<byte> mpfPayload,
        int mpfPayloadStartInFile,
        out int secondaryOffsetInFile,
        out int secondarySize)
    {
        secondaryOffsetInFile = -1;
        secondarySize = 0;

        if (mpfPayload.Length < 20)
            return false;

        int tiffStart = 4; // skip "MPF\0"
        int tiffStartInFile = mpfPayloadStartInFile + tiffStart;
        bool bigEndian;
        if (mpfPayload[tiffStart] == (byte)'M' && mpfPayload[tiffStart + 1] == (byte)'M')
            bigEndian = true;
        else if (mpfPayload[tiffStart] == (byte)'I' && mpfPayload[tiffStart + 1] == (byte)'I')
            bigEndian = false;
        else
            return false;

        static ushort ReadU16(ReadOnlySpan<byte> payload, int ts, int off, bool be) => be
            ? BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(ts + off, 2))
            : BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(ts + off, 2));
        static uint ReadU32(ReadOnlySpan<byte> payload, int ts, int off, bool be) => be
            ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(ts + off, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(ts + off, 4));

        if (tiffStart + 8 > mpfPayload.Length || ReadU16(mpfPayload, tiffStart, 2, bigEndian) != 0x002A)
            return false;

        int ifdOffset = (int)ReadU32(mpfPayload, tiffStart, 4, bigEndian);
        if (ifdOffset < 8 || tiffStart + ifdOffset + 2 > mpfPayload.Length)
            return false;

        int count = ReadU16(mpfPayload, tiffStart, ifdOffset, bigEndian);
        int entriesStart = ifdOffset + 2;
        if (tiffStart + entriesStart + count * 12 > mpfPayload.Length)
            return false;

        for (int i = 0; i < count; i++)
        {
            int eOff = entriesStart + i * 12;
            ushort tag = ReadU16(mpfPayload, tiffStart, eOff, bigEndian);
            if (tag != 0xB002)
                continue;

            uint byteCount = ReadU32(mpfPayload, tiffStart, eOff + 4, bigEndian);
            int valOffset = (int)ReadU32(mpfPayload, tiffStart, eOff + 8, bigEndian);
            if (byteCount < 32 || valOffset < 8 || tiffStart + valOffset + 32 > mpfPayload.Length)
                return false;

            int img1Off = valOffset + 16; // Second MP Entry
            uint size = ReadU32(mpfPayload, tiffStart, img1Off + 4, bigEndian);
            uint dataOffset = ReadU32(mpfPayload, tiffStart, img1Off + 8, bigEndian);
            if (size == 0 || dataOffset == 0)
                return false;

            secondaryOffsetInFile = tiffStartInFile + (int)dataOffset;
            secondarySize = (int)size;
            return true;
        }

        return false;
    }

    private static bool TryParseGContainerGainMapLength(string xmp, out int length)
    {
        length = 0;
        if (!xmp.Contains("GainMap", StringComparison.OrdinalIgnoreCase))
            return false;

        // Match GContainer Item with Semantic="GainMap" and Length="12345" (either order in element or attributes)
        var m = Regex.Match(xmp, @"GainMap[^>]{0,200}?Item:Length=""(\d+)""|Item:Length=""(\d+)""[^>]{0,200}?GainMap", RegexOptions.Singleline);
        if (!m.Success)
            m = Regex.Match(xmp, @"Item:Semantic=""GainMap"".*?<Item:Length>(\d+)</Item:Length>", RegexOptions.Singleline);

        if (m.Success)
        {
            string val = m.Groups[1].Success ? m.Groups[1].Value : (m.Groups[2].Success ? m.Groups[2].Value : string.Empty);
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len) && len > 0)
            {
                length = len;
                return true;
            }
        }
        return false;
    }

    private static bool TryParseIso21496Payload(ReadOnlySpan<byte> data, out GainMapMetadata? metadata)
    {
        metadata = null;
        if (data.Length < 61)
            return false;

        ushort minVer = BinaryPrimitives.ReadUInt16BigEndian(data[0..2]);
        if (minVer != 0)
            return false;

        byte flags = data[4];
        bool isMultichannel = (flags & 0x80) != 0;
        bool useBaseColourSpace = (flags & 0x40) != 0;
        int channels = isMultichannel ? 3 : 1;
        int requiredLen = 21 + channels * 40;
        if (data.Length < requiredLen)
            return false;

        static float ReadUnsignedRational(ReadOnlySpan<byte> s)
        {
            uint n = BinaryPrimitives.ReadUInt32BigEndian(s[0..4]);
            uint d = BinaryPrimitives.ReadUInt32BigEndian(s[4..8]);
            return d == 0 ? 0.0f : (float)((double)n / d);
        }

        static float ReadSignedRational(ReadOnlySpan<byte> s)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(s[0..4]);
            uint d = BinaryPrimitives.ReadUInt32BigEndian(s[4..8]);
            return d == 0 ? 0.0f : (float)((double)n / d);
        }

        var meta = new GainMapMetadata
        {
            IsMultichannel = isMultichannel,
            UseBaseColourSpace = useBaseColourSpace,
            BaseRenditionIsHdr = false,
            BaseHdrHeadroom = ReadUnsignedRational(data[5..13]),
            AlternateHdrHeadroom = ReadUnsignedRational(data[13..21]),
        };

        int offset = 21;
        for (int c = 0; c < channels; c++)
        {
            meta.GainMapMin[c] = ReadSignedRational(data.Slice(offset + 0, 8));
            meta.GainMapMax[c] = ReadSignedRational(data.Slice(offset + 8, 8));
            meta.Gamma[c] = MathF.Max(1e-4f, ReadUnsignedRational(data.Slice(offset + 16, 8)));
            meta.OffsetSdr[c] = ReadSignedRational(data.Slice(offset + 24, 8));
            meta.OffsetHdr[c] = ReadSignedRational(data.Slice(offset + 32, 8));
            offset += 40;
        }

        if (!isMultichannel)
            meta.SetUniform(meta.GainMapMin[0], meta.GainMapMax[0], meta.Gamma[0], meta.OffsetSdr[0], meta.OffsetHdr[0]);

        metadata = meta;
        return true;
    }

    private static bool TryParseXmpMetadata(string xmp, out GainMapMetadata? metadata)
    {
        metadata = null;

        if (xmp.Contains("hdrgm:", StringComparison.OrdinalIgnoreCase)
            && (xmp.Contains("GainMapMax", StringComparison.OrdinalIgnoreCase)
                || xmp.Contains("HDRCapacityMax", StringComparison.OrdinalIgnoreCase)))
        {
            var meta = new GainMapMetadata();
            if (!TryGetXmpFloats(xmp, "hdrgm:GainMapMax", out float[]? maxArr) || maxArr == null)
                return false;

            TryGetXmpFloats(xmp, "hdrgm:GainMapMin", out float[]? minArr);
            TryGetXmpFloats(xmp, "hdrgm:Gamma", out float[]? gammaArr);
            TryGetXmpFloats(xmp, "hdrgm:OffsetSDR", out float[]? offSdrArr);
            TryGetXmpFloats(xmp, "hdrgm:OffsetHDR", out float[]? offHdrArr);

            if (TryGetXmpFloats(xmp, "hdrgm:HDRCapacityMax", out float[]? capMaxArr) && capMaxArr is { Length: >= 1 })
                meta.AlternateHdrHeadroom = capMaxArr[0];
            if (TryGetXmpFloats(xmp, "hdrgm:HDRCapacityMin", out float[]? capMinArr) && capMinArr is { Length: >= 1 })
                meta.BaseHdrHeadroom = capMinArr[0];

            var baseHdrMatch = Regex.Match(xmp, @"hdrgm:BaseRenditionIsHDR\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (baseHdrMatch.Success)
                meta.BaseRenditionIsHdr = string.Equals(baseHdrMatch.Groups[1].Value.Trim(), "True", StringComparison.OrdinalIgnoreCase);

            bool multi = maxArr.Length == 3
                      || (minArr?.Length == 3)
                      || (gammaArr?.Length == 3);
            meta.IsMultichannel = multi;

            for (int c = 0; c < 3; c++)
            {
                meta.GainMapMax[c] = maxArr[Math.Min(c, maxArr.Length - 1)];
                meta.GainMapMin[c] = minArr is { Length: > 0 } ? minArr[Math.Min(c, minArr.Length - 1)] : 0.0f;
                meta.Gamma[c] = MathF.Max(1e-4f, gammaArr is { Length: > 0 } ? gammaArr[Math.Min(c, gammaArr.Length - 1)] : 1.0f);
                meta.OffsetSdr[c] = offSdrArr is { Length: > 0 } ? offSdrArr[Math.Min(c, offSdrArr.Length - 1)] : (1.0f / 64.0f);
                meta.OffsetHdr[c] = offHdrArr is { Length: > 0 } ? offHdrArr[Math.Min(c, offHdrArr.Length - 1)] : (1.0f / 64.0f);
            }

            metadata = meta;
            return true;
        }

        // Apple HDRGainMapHeadroom (fallback when ISO 21496-1 APP2 isn't present)
        var appleMatch = Regex.Match(xmp, @"HDRGainMapHeadroom[^>""]*[=>""]\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase);
        if (appleMatch.Success && float.TryParse(appleMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float headroom) && headroom > 1.0f)
        {
            var meta = new GainMapMetadata { IsMultichannel = false, AlternateHdrHeadroom = MathF.Log2(headroom) };
            meta.SetUniform(0.0f, MathF.Log2(headroom), 1.0f, 1.0f / 64.0f, 1.0f / 64.0f);
            metadata = meta;
            return true;
        }

        return false;
    }

    private static bool TryGetXmpFloats(string xmp, string tagName, out float[]? values)
    {
        values = null;
        string escaped = Regex.Escape(tagName);

        // Attribute form: hdrgm:GainMapMax="2.32"
        var attr = Regex.Match(xmp, escaped + @"\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        if (attr.Success && float.TryParse(attr.Groups[1].Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float single))
        {
            values = new[] { single };
            return true;
        }

        // Element form: <hdrgm:GainMapMax>2.32</hdrgm:GainMapMax> or <hdrgm:GainMapMax><rdf:Seq><rdf:li>...</rdf:li>...</rdf:Seq></hdrgm:GainMapMax>
        var elem = Regex.Match(xmp, $@"<{escaped}[^>]*>(.*?)</{escaped}>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!elem.Success)
            return false;

        string inner = elem.Groups[1].Value;
        var liMatches = Regex.Matches(inner, @"<rdf:li[^>]*>([^<]+)</rdf:li>", RegexOptions.IgnoreCase);
        if (liMatches.Count > 0)
        {
            var list = new List<float>();
            foreach (Match m in liMatches)
            {
                if (float.TryParse(m.Groups[1].Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                    list.Add(v);
            }
            if (list.Count > 0)
            {
                values = list.ToArray();
                return true;
            }
        }

        if (float.TryParse(inner.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float elemSingle))
        {
            values = new[] { elemSingle };
            return true;
        }

        return false;
    }

    private static byte[] EncodeJpegBytes(
        int width,
        int height,
        System.Windows.Media.PixelFormat format,
        int stride,
        byte[] pixels,
        int quality)
    {
        var source = BitmapSource.Create(width, height, 96.0, 96.0, format, null, pixels, stride);
        source.Freeze();

        using var ms = new MemoryStream();
        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) };
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static bool TryDecodeJpegToBgr24(Stream stream, out int width, out int height, out byte[] bgr24)
    {
        width = 0;
        height = 0;
        bgr24 = Array.Empty<byte>();

        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return false;

            BitmapSource frame = decoder.Frames[0];
            if (frame.Format != PixelFormats.Bgr24)
            {
                var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0.0);
                converted.Freeze();
                frame = converted;
            }

            width = frame.PixelWidth;
            height = frame.PixelHeight;
            int stride = width * 3;
            bgr24 = new byte[height * stride];
            frame.CopyPixels(bgr24, stride, 0);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][UltraHDR] JPEG decode failed: {ex.Message}");
            return false;
        }
    }

    private static string BuildPrimaryGContainerXmp(int secondaryJpegLength)
    {
        return
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"Adobe XMP Core 5.1.2\">\n" +
            "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
            "    <rdf:Description rdf:about=\"\"\n" +
            "      xmlns:Container=\"http://ns.google.com/photos/1.0/container/\"\n" +
            "      xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"\n" +
            "      xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\"\n" +
            "      hdrgm:Version=\"1.0\">\n" +
            "      <Container:Directory>\n" +
            "        <rdf:Seq>\n" +
            "          <rdf:li rdf:parseType=\"Resource\">\n" +
            "            <Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/>\n" +
            "          </rdf:li>\n" +
            "          <rdf:li rdf:parseType=\"Resource\">\n" +
            "            <Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"" + secondaryJpegLength.ToString(CultureInfo.InvariantCulture) + "\"/>\n" +
            "          </rdf:li>\n" +
            "        </rdf:Seq>\n" +
            "      </Container:Directory>\n" +
            "    </rdf:Description>\n" +
            "  </rdf:RDF>\n" +
            "</x:xmpmeta>";
    }

    private static string BuildSecondaryHdrgmXmp(bool isMultichannel, float[] gainMapMin, float[] gainMapMax, float capMin, float capMax)
    {
        if (!isMultichannel)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"Adobe XMP Core 5.1.2\">\n" +
                "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
                "    <rdf:Description rdf:about=\"\"\n" +
                "      xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\"\n" +
                "      hdrgm:Version=\"1.0\"\n" +
                "      hdrgm:GainMapMin=\"{0:0.######}\"\n" +
                "      hdrgm:GainMapMax=\"{1:0.######}\"\n" +
                "      hdrgm:Gamma=\"1.0\"\n" +
                "      hdrgm:OffsetSDR=\"0.015625\"\n" +
                "      hdrgm:OffsetHDR=\"0.015625\"\n" +
                "      hdrgm:HDRCapacityMin=\"{2:0.######}\"\n" +
                "      hdrgm:HDRCapacityMax=\"{3:0.######}\"\n" +
                "      hdrgm:BaseRenditionIsHDR=\"False\"/>\n" +
                "  </rdf:RDF>\n" +
                "</x:xmpmeta>",
                gainMapMin[0],
                gainMapMax[0],
                capMin,
                capMax);
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"Adobe XMP Core 5.1.2\">\n" +
            "  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n" +
            "    <rdf:Description rdf:about=\"\"\n" +
            "      xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\"\n" +
            "      hdrgm:Version=\"1.0\"\n" +
            "      hdrgm:HDRCapacityMin=\"{6:0.######}\"\n" +
            "      hdrgm:HDRCapacityMax=\"{7:0.######}\"\n" +
            "      hdrgm:BaseRenditionIsHDR=\"False\">\n" +
            "      <hdrgm:GainMapMin><rdf:Seq><rdf:li>{0:0.######}</rdf:li><rdf:li>{1:0.######}</rdf:li><rdf:li>{2:0.######}</rdf:li></rdf:Seq></hdrgm:GainMapMin>\n" +
            "      <hdrgm:GainMapMax><rdf:Seq><rdf:li>{3:0.######}</rdf:li><rdf:li>{4:0.######}</rdf:li><rdf:li>{5:0.######}</rdf:li></rdf:Seq></hdrgm:GainMapMax>\n" +
            "      <hdrgm:Gamma><rdf:Seq><rdf:li>1.0</rdf:li><rdf:li>1.0</rdf:li><rdf:li>1.0</rdf:li></rdf:Seq></hdrgm:Gamma>\n" +
            "      <hdrgm:OffsetSDR><rdf:Seq><rdf:li>0.015625</rdf:li><rdf:li>0.015625</rdf:li><rdf:li>0.015625</rdf:li></rdf:Seq></hdrgm:OffsetSDR>\n" +
            "      <hdrgm:OffsetHDR><rdf:Seq><rdf:li>0.015625</rdf:li><rdf:li>0.015625</rdf:li><rdf:li>0.015625</rdf:li></rdf:Seq></hdrgm:OffsetHDR>\n" +
            "    </rdf:Description>\n" +
            "  </rdf:RDF>\n" +
            "</x:xmpmeta>",
            gainMapMin[0], gainMapMin[1], gainMapMin[2],
            gainMapMax[0], gainMapMax[1], gainMapMax[2],
            capMin, capMax);
    }

    private static byte[] BuildXmpApp1Segment(string xml)
    {
        byte[] xmlBytes = Encoding.UTF8.GetBytes(xml);
        int payloadLen = XmpNamespaceBytes.Length + xmlBytes.Length;
        byte[] seg = new byte[4 + payloadLen];
        seg[0] = 0xFF;
        seg[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(2, 2), (ushort)(2 + payloadLen));
        Buffer.BlockCopy(XmpNamespaceBytes, 0, seg, 4, XmpNamespaceBytes.Length);
        Buffer.BlockCopy(xmlBytes, 0, seg, 4 + XmpNamespaceBytes.Length, xmlBytes.Length);
        return seg;
    }

    private static byte[] BuildIso21496VersionOnlyApp2Segment()
    {
        int payloadLen = Iso21496UrnBytes.Length + 4;
        byte[] seg = new byte[4 + payloadLen];
        seg[0] = 0xFF;
        seg[1] = 0xE2;
        BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(2, 2), (ushort)(2 + payloadLen));
        Buffer.BlockCopy(Iso21496UrnBytes, 0, seg, 4, Iso21496UrnBytes.Length);
        // minimum_version = 0, writer_version = 0
        return seg;
    }

    private static byte[] BuildIso21496App2Segment(bool isMultichannel, float[] gainMapMin, float[] gainMapMax, float capMin, float capMax)
    {
        const uint denom = 65536;
        int channels = isMultichannel ? 3 : 1;
        int bodyLen = 21 + channels * 40;
        int payloadLen = Iso21496UrnBytes.Length + bodyLen;
        byte[] seg = new byte[4 + payloadLen];
        seg[0] = 0xFF;
        seg[1] = 0xE2;
        BinaryPrimitives.WriteUInt16BigEndian(seg.AsSpan(2, 2), (ushort)(2 + payloadLen));
        Buffer.BlockCopy(Iso21496UrnBytes, 0, seg, 4, Iso21496UrnBytes.Length);

        var body = seg.AsSpan(4 + Iso21496UrnBytes.Length, bodyLen);
        BinaryPrimitives.WriteUInt16BigEndian(body[0..2], 0); // minimum_version
        BinaryPrimitives.WriteUInt16BigEndian(body[2..4], 0); // writer_version
        body[4] = (byte)(0x40 | (isMultichannel ? 0x80 : 0x00)); // use_base_colour_space = 1

        // base_hdr_headroom
        WriteURational(body[5..13], (uint)Math.Clamp(Math.Round(capMin * denom), 0, uint.MaxValue), denom);
        // alternate_hdr_headroom
        WriteURational(body[13..21], (uint)Math.Clamp(Math.Round(capMax * denom), 1, uint.MaxValue), denom);

        int offset = 21;
        for (int c = 0; c < channels; c++)
        {
            WriteSRational(body.Slice(offset + 0, 8), (int)Math.Clamp(Math.Round(gainMapMin[c] * denom), int.MinValue, int.MaxValue), denom);
            WriteSRational(body.Slice(offset + 8, 8), (int)Math.Clamp(Math.Round(gainMapMax[c] * denom), int.MinValue, int.MaxValue), denom);
            WriteURational(body.Slice(offset + 16, 8), 1, 1);   // gamma = 1/1
            WriteSRational(body.Slice(offset + 24, 8), 1, 64);  // base_offset = 1/64
            WriteSRational(body.Slice(offset + 32, 8), 1, 64);  // alternate_offset = 1/64
            offset += 40;
        }
        return seg;

        static void WriteURational(Span<byte> dst, uint n, uint d)
        {
            BinaryPrimitives.WriteUInt32BigEndian(dst[0..4], n);
            BinaryPrimitives.WriteUInt32BigEndian(dst[4..8], d);
        }

        static void WriteSRational(Span<byte> dst, int n, uint d)
        {
            BinaryPrimitives.WriteInt32BigEndian(dst[0..4], n);
            BinaryPrimitives.WriteUInt32BigEndian(dst[4..8], d);
        }
    }

    private static byte[] InjectSegmentsAfterSoi(byte[] jpeg, bool skipApp0, params byte[][] segments)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            throw new InvalidDataException("Invalid JPEG SOI header.");

        int insertAt = 2;
        if (skipApp0 && jpeg.Length >= 6 && jpeg[2] == 0xFF && jpeg[3] == 0xE0)
        {
            int app0Len = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(4, 2));
            if (4 + app0Len < jpeg.Length)
                insertAt = 4 + app0Len;
        }

        int extraLen = 0;
        foreach (var s in segments)
            extraLen += s.Length;

        byte[] result = new byte[jpeg.Length + extraLen];
        Buffer.BlockCopy(jpeg, 0, result, 0, insertAt);
        int cursor = insertAt;
        foreach (var s in segments)
        {
            Buffer.BlockCopy(s, 0, result, cursor, s.Length);
            cursor += s.Length;
        }
        Buffer.BlockCopy(jpeg, insertAt, result, cursor, jpeg.Length - insertAt);
        return result;
    }

    private static byte[] InjectPrimarySegmentsAndMpf(
        byte[] baseJpeg,
        byte[] primaryXmp,
        byte[] primaryIso,
        int secondaryJpegLength)
    {
        int insertAt = 2;
        if (baseJpeg.Length >= 6 && baseJpeg[2] == 0xFF && baseJpeg[3] == 0xE0)
        {
            int app0Len = BinaryPrimitives.ReadUInt16BigEndian(baseJpeg.AsSpan(4, 2));
            if (4 + app0Len < baseJpeg.Length)
                insertAt = 4 + app0Len;
        }

        const int mpfSegmentLength = 90; // FF E2 + u16 len (88) + "MPF\0" (4) + 82B TIFF/IFD/MPEntries
        int totalInserted = primaryXmp.Length + primaryIso.Length + mpfSegmentLength;
        int primaryTotalLength = baseJpeg.Length + totalInserted;
        int mpfTiffStartInFile = insertAt + primaryXmp.Length + primaryIso.Length + 8; // 8 = FF E2 len(2) + "MPF\0"(4) -> wait: FF E2 (2) + len (2) + MPF\0 (4) = 8!
        int secondaryOffsetFromMpfTiff = primaryTotalLength - mpfTiffStartInFile;

        byte[] mpfSeg = new byte[mpfSegmentLength];
        mpfSeg[0] = 0xFF;
        mpfSeg[1] = 0xE2;
        BinaryPrimitives.WriteUInt16BigEndian(mpfSeg.AsSpan(2, 2), (ushort)(mpfSegmentLength - 2)); // 88
        Buffer.BlockCopy(MpfIdentifierBytes, 0, mpfSeg, 4, 4);

        var tiff = mpfSeg.AsSpan(8);
        // TIFF header: "MM", 0x002A, IFD0 offset = 8
        tiff[0] = (byte)'M';
        tiff[1] = (byte)'M';
        BinaryPrimitives.WriteUInt16BigEndian(tiff[2..4], 0x002A);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[4..8], 8);

        // IFD0 count = 3
        BinaryPrimitives.WriteUInt16BigEndian(tiff[8..10], 3);
        // Entry 0: 0xB000 MPFVersion ("0100")
        WriteIfdEntry(tiff.Slice(10, 12), 0xB000, 7, 4, 0x30313030u);
        // Entry 1: 0xB001 NumberOfImages (2)
        WriteIfdEntry(tiff.Slice(22, 12), 0xB001, 4, 1, 2u);
        // Entry 2: 0xB002 MPEntry (32 bytes at TIFF offset 50)
        WriteIfdEntry(tiff.Slice(34, 12), 0xB002, 7, 32, 50u);
        // Next IFD offset = 0
        BinaryPrimitives.WriteUInt32BigEndian(tiff[46..50], 0);

        // MPEntry[0] (Primary) at TIFF offset 50
        BinaryPrimitives.WriteUInt32BigEndian(tiff[50..54], 0x03000000u);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[54..58], (uint)primaryTotalLength);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[58..62], 0u);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[62..66], 0u);

        // MPEntry[1] (GainMap) at TIFF offset 66
        BinaryPrimitives.WriteUInt32BigEndian(tiff[66..70], 0x00000000u);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[70..74], (uint)secondaryJpegLength);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[74..78], (uint)secondaryOffsetFromMpfTiff);
        BinaryPrimitives.WriteUInt32BigEndian(tiff[78..82], 0u);

        return InjectSegmentsAfterSoi(baseJpeg, skipApp0: true, primaryXmp, primaryIso, mpfSeg);

        static void WriteIfdEntry(Span<byte> entry, ushort tag, ushort type, uint count, uint valueOrOffset)
        {
            BinaryPrimitives.WriteUInt16BigEndian(entry[0..2], tag);
            BinaryPrimitives.WriteUInt16BigEndian(entry[2..4], type);
            BinaryPrimitives.WriteUInt32BigEndian(entry[4..8], count);
            BinaryPrimitives.WriteUInt32BigEndian(entry[8..12], valueOrOffset);
        }
    }
}
