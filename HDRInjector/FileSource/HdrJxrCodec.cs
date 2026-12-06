using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using HDRInjector.Models;
using Vortice.WIC;

namespace HDRInjector.FileSource;

/// <summary>
/// Windows HDR スクリーンショット (.jxr / .wdp / .hdp) の WIC scRGB FP16 / Float / FixedPoint デコーダー。
/// </summary>
public static class HdrJxrCodec
{
    private static readonly HashSet<Guid> HdrPixelFormats = new()
    {
        PixelFormat.Format64bppRGBAHalf,
        PixelFormat.Format64bppPRGBAHalf,
        PixelFormat.Format64bppRGBHalf,
        PixelFormat.Format48bppRGBHalf,
        PixelFormat.Format128bppRGBAFloat,
        PixelFormat.Format128bppPRGBAFloat,
        PixelFormat.Format128bppRGBFloat,
        PixelFormat.Format96bppRGBFloat,
        PixelFormat.Format64bppRGBAFixedPoint,
        PixelFormat.Format48bppRGBFixedPoint,
        PixelFormat.Format96bppRGBFixedPoint,
        PixelFormat.Format32bppRGBE,
    };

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

        if (!File.Exists(filePath))
            return false;

        try
        {
            using var factory = new IWICImagingFactory2();
            using var decoder = factory.CreateDecoderFromFileName(
                filePath,
                FileAccess.Read,
                DecodeOptions.CacheOnLoad);

            if (decoder.FrameCount == 0)
                return false;

            using var frame = decoder.GetFrame(0);
            Guid srcFormat = frame.PixelFormat;
            if (!HdrPixelFormats.Contains(srcFormat))
                return false;

            var size = frame.Size;
            width = size.Width;
            height = size.Height;
            if (width <= 0 || height <= 0)
                return false;

            float[] rgbaFloat = new float[width * height * 4];
            int stride = width * 16;
            int byteSize = height * stride;
            unsafe
            {
                fixed (float* pFloat = rgbaFloat)
                {
                    if (srcFormat == PixelFormat.Format128bppRGBAFloat)
                    {
                        frame.CopyPixels(stride, byteSize, (IntPtr)pFloat);
                    }
                    else
                    {
                        using var converter = factory.CreateFormatConverter();
                        if (!converter.CanConvert(srcFormat, PixelFormat.Format128bppRGBAFloat))
                            return false;

                        converter.Initialize(
                            frame,
                            PixelFormat.Format128bppRGBAFloat,
                            BitmapDitherType.None,
                            null,
                            0.0,
                            BitmapPaletteType.Custom);
                        converter.CopyPixels(stride, byteSize, (IntPtr)pFloat);
                    }
                }
            }

            // WIC FP16/Float JXR (scRGB) uses 1.0 = 80 nits; normalize to pipeline SDR white.
            float scRgbToPipeline = HdrColorMath.ScRgbReferenceWhiteNits / MathF.Max(1.0f, sdrWhiteNits);
            int wLocal = width;
            int hLocal = height;
            int pixelCount = wLocal * hLocal;
            rgba16fPremul = new Half[pixelCount * 4];
            Half[] dst = rgba16fPremul;

            Parallel.For(0, hLocal, y =>
            {
                int rowOff = y * wLocal * 4;
                for (int x = 0; x < wLocal; x++)
                {
                    int i = rowOff + x * 4;
                    float r = rgbaFloat[i + 0];
                    float g = rgbaFloat[i + 1];
                    float b = rgbaFloat[i + 2];
                    float a = rgbaFloat[i + 3];

                    r = float.IsFinite(r) ? r * scRgbToPipeline : 0.0f;
                    g = float.IsFinite(g) ? g * scRgbToPipeline : 0.0f;
                    b = float.IsFinite(b) ? b * scRgbToPipeline : 0.0f;
                    a = Math.Clamp(float.IsFinite(a) ? a : 1.0f, 0.0f, 1.0f);

                    dst[i + 0] = (Half)(HdrColorMath.ExtendedSrgbEncode(r) * a);
                    dst[i + 1] = (Half)(HdrColorMath.ExtendedSrgbEncode(g) * a);
                    dst[i + 2] = (Half)(HdrColorMath.ExtendedSrgbEncode(b) * a);
                    dst[i + 3] = (Half)a;
                }
            });

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][JXR] Decode failed for '{filePath}': {ex.Message}");
            width = 0;
            height = 0;
            rgba16fPremul = Array.Empty<Half>();
            return false;
        }
    }
}
