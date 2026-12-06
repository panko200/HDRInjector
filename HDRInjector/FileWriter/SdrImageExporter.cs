using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HDRInjector.Models;
using HDRInjector.Settings;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;

namespace HDRInjector.FileWriter;

/// <summary>
/// Writes HDR→SDR tone-mapped still images (PNG / transparent PNG / JPEG)
/// and converts FP16 frames to premultiplied R8G8B8A8_UNorm D2D bitmaps.
/// </summary>
public static class SdrImageExporter
{
    public static void WriteSdrImageFromFp16(
        string filePath,
        IntPtr fp16Ptr,
        int rowPitch,
        int width,
        int height,
        bool includeAlpha,
        bool isJpeg,
        float sdrWhiteScale,
        SdrToneMapOperator op,
        float sourcePeakNits,
        float exposureEv)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");

        bool effectiveAlpha = includeAlpha && !isJpeg;
        byte[] rgba = new byte[width * height * 4];
        HdrColorMath.ConvertFp16BufferToSdrRgba8(
            fp16Ptr,
            rowPitch,
            width,
            height,
            effectiveAlpha,
            premultiplyOutput: false,
            sdrWhiteScale,
            op,
            sourcePeakNits,
            exposureEv,
            rgba);

        BitmapSource bitmapSource;
        if (effectiveAlpha)
        {
            byte[] bgra = new byte[width * height * 4];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                bgra[i + 0] = rgba[i + 2];
                bgra[i + 1] = rgba[i + 1];
                bgra[i + 2] = rgba[i + 0];
                bgra[i + 3] = rgba[i + 3];
            }
            bitmapSource = BitmapSource.Create(
                width,
                height,
                96.0,
                96.0,
                PixelFormats.Bgra32,
                null,
                bgra,
                width * 4);
        }
        else
        {
            int pixelCount = width * height;
            byte[] bgr = new byte[pixelCount * 3];
            for (int p = 0; p < pixelCount; p++)
            {
                int si = p * 4;
                int di = p * 3;
                bgr[di + 0] = rgba[si + 2];
                bgr[di + 1] = rgba[si + 1];
                bgr[di + 2] = rgba[si + 0];
            }
            bitmapSource = BitmapSource.Create(
                width,
                height,
                96.0,
                96.0,
                PixelFormats.Bgr24,
                null,
                bgr,
                width * 3);
        }

        bitmapSource.Freeze();

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        BitmapEncoder encoder = isJpeg
            ? new JpegBitmapEncoder { QualityLevel = 95 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmapSource));
        encoder.Save(fs);
    }

    public static ID2D1Bitmap1 CreateToneMappedSdrBitmap(
        IGraphicsDevicesAndContext devices,
        ID2D1Bitmap1 fp16Bitmap,
        bool includeAlpha)
    {
        if (devices == null) throw new ArgumentNullException(nameof(devices));
        if (fp16Bitmap == null) throw new ArgumentNullException(nameof(fp16Bitmap));

        using var surface = fp16Bitmap.Surface;
        using var sourceTex = surface.QueryInterface<ID3D11Texture2D>();
        var desc = sourceTex.Description;
        if (desc.Format != Format.R16G16B16A16_Float)
            throw new InvalidOperationException($"Expected R16G16B16A16_Float bitmap, got {desc.Format}.");

        var settings = HdrInjectorSettings.Default;
        float sdrWhiteScale = HdrPreviewManager.GetActiveSdrWhiteScale();
        var op = settings.SdrToneMapOperator;
        float peakNits = (float)settings.SdrToneMapPeakNits;
        float exposureEv = (float)settings.SdrToneMapExposureEv;

        byte[] rgba = new byte[desc.Width * desc.Height * 4];
        bool convertedGpu = false;
        try
        {
            using var gpuConverter = new SdrExportGpuConverter(sourceTex.Device);
            gpuConverter.ConvertToRgba8(
                sourceTex,
                sdrWhiteScale,
                op,
                peakNits,
                exposureEv,
                includeAlpha,
                premultiplyOut: true,
                rgba);
            convertedGpu = true;
        }
        catch
        {
            // Fall back to CPU staging conversion below.
        }

        if (!convertedGpu)
        {
            var stagingDesc = new Texture2DDescription
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            };
            using var staging = sourceTex.Device.CreateTexture2D(stagingDesc);
            var ctx = sourceTex.Device.ImmediateContext;
            ctx.CopyResource(staging, sourceTex);
            var mapped = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                HdrColorMath.ConvertFp16BufferToSdrRgba8(
                    mapped.DataPointer,
                    mapped.RowPitch,
                    desc.Width,
                    desc.Height,
                    includeAlpha,
                    premultiplyOutput: true,
                    sdrWhiteScale,
                    op,
                    peakNits,
                    exposureEv,
                    rgba);
            }
            finally
            {
                ctx.Unmap(staging, 0);
            }
        }

        var bitmapProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.R8G8B8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96.0f,
            96.0f,
            BitmapOptions.None);

        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            return devices.DeviceContext.CreateBitmap(
                new SizeI(desc.Width, desc.Height),
                handle.AddrOfPinnedObject(),
                desc.Width * 4,
                bitmapProps);
        }
        finally
        {
            handle.Free();
        }
    }
}
