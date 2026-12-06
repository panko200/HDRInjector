using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HDRInjector.Settings;

namespace HDRInjector.Models;

/// <summary>
/// Shared CPU-side HDR color space, transfer function, and gamut conversion utilities.
/// Matches the HLSL shaders (extended sign-preserving sRGB pipeline encoding, PQ ST 2084, HLG ARIB STD-B67).
/// </summary>
public static class HdrColorMath
{
    public const float ScRgbReferenceWhiteNits = 80.0f;

    // SMPTE ST 2084 (PQ) constants
    private const float PqM1 = 2610.0f / 16384.0f;
    private const float PqM2 = 2523.0f / 32.0f;
    private const float PqC1 = 3424.0f / 4096.0f;
    private const float PqC2 = 2413.0f / 128.0f;
    private const float PqC3 = 2392.0f / 128.0f;

    // ARIB STD-B67 (HLG) constants
    private const float HlgA = 0.17883277f;
    private const float HlgB = 0.28466892f;
    private const float HlgC = 0.55991073f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ExtendedSrgbDecode(float x)
    {
        if (x == 0.0f || !float.IsFinite(x))
            return 0.0f;
        float abs = MathF.Abs(x);
        float decoded = abs <= 0.04045f
            ? abs / 12.92f
            : MathF.Pow((abs + 0.055f) / 1.055f, 2.4f);
        return x < 0.0f ? -decoded : decoded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ExtendedSrgbEncode(float x)
    {
        if (x == 0.0f || !float.IsFinite(x))
            return 0.0f;
        float abs = MathF.Abs(x);
        float encoded = abs <= 0.0031308f
            ? 12.92f * abs
            : 1.055f * MathF.Pow(abs, 1.0f / 2.4f) - 0.055f;
        return x < 0.0f ? -encoded : encoded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float PqToNits(float pq)
    {
        float n = Math.Clamp(pq, 0.0f, 1.0f);
        if (n <= 0.0f) return 0.0f;
        float nM2 = MathF.Pow(n, 1.0f / PqM2);
        float num = MathF.Max(nM2 - PqC1, 0.0f);
        float den = MathF.Max(PqC2 - PqC3 * nM2, 1e-6f);
        return MathF.Pow(num / den, 1.0f / PqM1) * 10000.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float NitsToPq(float nits)
    {
        float x = Math.Clamp(nits / 10000.0f, 0.0f, 1.0f);
        if (x <= 0.0f) return 0.0f;
        float p = MathF.Pow(x, PqM1);
        return Math.Clamp(MathF.Pow((PqC1 + PqC2 * p) / (1.0f + PqC3 * p), PqM2), 0.0f, 1.0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float HlgToNits(float hlg)
    {
        float e = Math.Clamp(hlg, 0.0f, 1.0f);
        float sceneLight = e <= 0.5f
            ? (e * e) / 3.0f
            : (MathF.Exp((e - HlgC) / HlgA) + HlgB) / 12.0f;
        return sceneLight * 1000.0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float NitsToHlg(float nits)
    {
        float e = Math.Clamp(nits / 1000.0f, 0.0f, 1.0f);
        if (e <= 0.0f) return 0.0f;
        return e <= (1.0f / 12.0f)
            ? MathF.Sqrt(3.0f * e)
            : HlgA * MathF.Log(12.0f * e - HlgB) + HlgC;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float r, float g, float b) Bt2020ToRec709(float r, float g, float b)
    {
        return (
            1.6604910f * r - 0.5876411f * g - 0.0728499f * b,
            -0.1245505f * r + 1.1328999f * g - 0.0083494f * b,
            -0.0181508f * r - 0.1005789f * g + 1.1187297f * b
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float r, float g, float b) Rec709ToBt2020(float r, float g, float b)
    {
        return (
            0.6274040f * r + 0.3292820f * g + 0.0433136f * b,
            0.0690970f * r + 0.9195400f * g + 0.0113623f * b,
            0.0163910f * r + 0.0880130f * g + 0.8955950f * b
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float r, float g, float b) DisplayP3ToRec709(float r, float g, float b)
    {
        return (
            1.2249401f * r - 0.2249401f * g + 0.0000000f * b,
            -0.0420569f * r + 1.0420569f * g + 0.0000000f * b,
            -0.0196376f * r - 0.0786361f * g + 1.0982737f * b
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float r, float g, float b) Rec709ToDisplayP3(float r, float g, float b)
    {
        return (
            0.8224621f * r + 0.1775380f * g + 0.0000000f * b,
            0.0331941f * r + 0.9668058f * g + 0.0000000f * b,
            0.0170827f * r + 0.0723974f * g + 0.9105199f * b
        );
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Bt2020Luminance(float r, float g, float b)
    {
        return 0.2627f * r + 0.6780f * g + 0.0593f * b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Rec709Luminance(float r, float g, float b)
    {
        return 0.2126f * r + 0.7152f * g + 0.0722f * b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float r, float g, float b) GamutCompressRec709(float r, float g, float b)
    {
        float y = Rec709Luminance(r, g, b);
        if (y <= 0.0f || !float.IsFinite(y))
            return (0.0f, 0.0f, 0.0f);

        float minC = MathF.Min(r, MathF.Min(g, b));
        if (minC < 0.0f)
        {
            float t = y / MathF.Max(y - minC, 1e-6f);
            r = y + (r - y) * t;
            g = y + (g - y) * t;
            b = y + (b - y) * t;
        }

        return (MathF.Max(0.0f, r), MathF.Max(0.0f, g), MathF.Max(0.0f, b));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HablePartial(float x)
    {
        const float A = 0.15f;
        const float B = 0.50f;
        const float C = 0.10f;
        const float D = 0.20f;
        const float E = 0.02f;
        const float F = 0.30f;
        return ((x * (A * x + C * B) + D * E) / (x * (A * x + B) + D * F)) - (E / F);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AcesCurve(float x)
    {
        return (x * (2.51f * x + 0.03f)) / (x * (2.43f * x + 0.59f) + 0.14f);
    }

    public static float ToneMapLuminance(
        float yLinear,
        float sdrWhiteNits,
        float sourcePeakNits,
        SdrToneMapOperator op)
    {
        if (yLinear <= 0.0f || !float.IsFinite(yLinear))
            return 0.0f;

        float safeSdrWhite = MathF.Max(1.0f, sdrWhiteNits);
        float safePeakNits = MathF.Max(sourcePeakNits, safeSdrWhite + 1.0f);
        float peakRatio = MathF.Max(1.01f, safePeakNits / safeSdrWhite);

        switch (op)
        {
            case SdrToneMapOperator.SoftShoulder:
            {
                const float k = 0.80f;
                const float h = 0.20f;
                if (yLinear <= k)
                    return yLinear;
                float d = yLinear - k;
                return Math.Clamp(k + h * (d / (d + h)), 0.0f, 1.0f);
            }
            case SdrToneMapOperator.Hable:
            {
                const float bias = 2.0f;
                float whiteScale = 1.0f / MathF.Max(HablePartial(peakRatio * bias), 1e-6f);
                return Math.Clamp(HablePartial(yLinear * bias) * whiteScale, 0.0f, 1.0f);
            }
            case SdrToneMapOperator.Aces:
            {
                const float bias = 0.6f;
                float whiteScale = 1.0f / MathF.Max(AcesCurve(peakRatio * bias), 1e-6f);
                return Math.Clamp(AcesCurve(yLinear * bias) * whiteScale, 0.0f, 1.0f);
            }
            case SdrToneMapOperator.Bt2390:
            default:
            {
                float lw = NitsToPq(safePeakNits);
                float maxLum = NitsToPq(safeSdrWhite) / MathF.Max(lw, 1e-6f);
                float ks = Math.Clamp(1.5f * maxLum - 0.5f, 0.0f, 0.95f);
                float e1 = NitsToPq(yLinear * safeSdrWhite) / MathF.Max(lw, 1e-6f);
                float e2;
                if (e1 <= ks)
                {
                    e2 = e1;
                }
                else if (e1 >= 1.0f)
                {
                    e2 = maxLum;
                }
                else
                {
                    float t = (e1 - ks) / MathF.Max(1.0f - ks, 1e-6f);
                    float t2 = t * t;
                    float t3 = t2 * t;
                    e2 = (2.0f * t3 - 3.0f * t2 + 1.0f) * ks
                       + (t3 - 2.0f * t2 + t) * (1.0f - ks)
                       + (-2.0f * t3 + 3.0f * t2) * maxLum;
                }
                return Math.Clamp(PqToNits(e2 * lw) / safeSdrWhite, 0.0f, 1.0f);
            }
        }
    }

    public static (float sr, float sg, float sb) ToneMapHdrLinearToSdrSrgb(
        float rLin,
        float gLin,
        float bLin,
        float sdrWhiteNits,
        SdrToneMapOperator op,
        float sourcePeakNits,
        float exposureEv)
    {
        float r = float.IsFinite(rLin) ? rLin : 0.0f;
        float g = float.IsFinite(gLin) ? gLin : 0.0f;
        float b = float.IsFinite(bLin) ? bLin : 0.0f;

        float exposureScale = MathF.Pow(2.0f, Math.Clamp(exposureEv, -4.0f, 4.0f));
        r *= exposureScale;
        g *= exposureScale;
        b *= exposureScale;

        // Per-channel tone mapping in BT.2020 linear space preserves saturated HDR highlights
        // without the pastel shift caused by luminance-only scaling + gray lerp.
        var (r2020, g2020, b2020) = Rec709ToBt2020(r, g, b);
        r2020 = MathF.Max(0.0f, r2020);
        g2020 = MathF.Max(0.0f, g2020);
        b2020 = MathF.Max(0.0f, b2020);

        float tr = ToneMapLuminance(r2020, sdrWhiteNits, sourcePeakNits, op);
        float tg = ToneMapLuminance(g2020, sdrWhiteNits, sourcePeakNits, op);
        float tb = ToneMapLuminance(b2020, sdrWhiteNits, sourcePeakNits, op);

        (r, g, b) = Bt2020ToRec709(tr, tg, tb);
        (r, g, b) = GamutCompressRec709(r, g, b);

        return (
            ExtendedSrgbEncode(Math.Clamp(r, 0.0f, 1.0f)),
            ExtendedSrgbEncode(Math.Clamp(g, 0.0f, 1.0f)),
            ExtendedSrgbEncode(Math.Clamp(b, 0.0f, 1.0f))
        );
    }

    public static unsafe void ConvertFp16BufferToSdrRgba8(
        IntPtr fp16Ptr,
        int srcRowPitch,
        int width,
        int height,
        bool includeAlpha,
        bool premultiplyOutput,
        float sdrWhiteScale,
        SdrToneMapOperator op,
        float sourcePeakNits,
        float exposureEv,
        byte[] dstRgba8)
    {
        float sdrWhiteNits = MathF.Max(1.0f, MathF.Max(0.01f, sdrWhiteScale) * ScRgbReferenceWhiteNits);
        byte* basePtr = (byte*)fp16Ptr;

        Parallel.For(0, height, y =>
        {
            ushort* srcRow = (ushort*)(basePtr + y * srcRowPitch);
            int dstOffset = y * width * 4;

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

                r = ExtendedSrgbDecode(r);
                g = ExtendedSrgbDecode(g);
                b = ExtendedSrgbDecode(b);

                var (sr, sg, sb) = ToneMapHdrLinearToSdrSrgb(r, g, b, sdrWhiteNits, op, sourcePeakNits, exposureEv);

                float outA = includeAlpha ? a : 1.0f;
                if (!includeAlpha)
                {
                    // Alpha was composited against black on clear(0,0,0,1), or weight with alpha if semi-transparent.
                }
                if (premultiplyOutput && includeAlpha)
                {
                    sr *= outA;
                    sg *= outA;
                    sb *= outA;
                }

                int di = dstOffset + x * 4;
                dstRgba8[di + 0] = (byte)Math.Clamp((int)MathF.Round(sr * 255.0f), 0, 255);
                dstRgba8[di + 1] = (byte)Math.Clamp((int)MathF.Round(sg * 255.0f), 0, 255);
                dstRgba8[di + 2] = (byte)Math.Clamp((int)MathF.Round(sb * 255.0f), 0, 255);
                dstRgba8[di + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255.0f), 0, 255);
            }
        });
    }
}
