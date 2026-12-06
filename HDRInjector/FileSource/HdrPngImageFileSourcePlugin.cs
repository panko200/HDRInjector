using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using HDRInjector.Settings;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace HDRInjector.FileSource;

/// <summary>
/// HDR 画像 (W3C HDR PNG / Ultra HDR Gain Map JPEG / Windows HDR JXR / OpenEXR) を読み込み、
/// R16G16B16A16_Float パイプライン sRGB ビットマップとして提供する画像読み込みプラグイン。
/// 通常の SDR 画像は null を返して YMM4 標準 WIC ローダーへ委譲する。
/// </summary>
public sealed class HdrPngImageFileSourcePlugin : IImageFileSourcePlugin
{
    public string Name => "HDR 画像読み込み (HDR PNG / Ultra HDR JPEG / JXR / EXR)";

    public unsafe ID2D1Bitmap? CreateBitmap(IGraphicsDevicesAndContext devices, string filePath)
    {
        if (!HdrInjectorSettings.Default.EnableHdr)
            return null;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".jxr" or ".wdp" or ".hdp" or ".exr"))
            return null;

        try
        {
            int width = 0, height = 0;
            Half[]? pixels = null;
            bool decoded = false;

            switch (ext)
            {
                case ".png":
                    if (HdrPngCodec.TryReadHdrMetadata(filePath, out var meta) && meta.IsHdr)
                    {
                        float sdrWhiteNits = HdrPreviewManager.GetActiveSdrWhiteNits();
                        decoded = HdrPngCodec.TryDecodeToFp16PipelineSrgb(filePath, sdrWhiteNits, out width, out height, out pixels);
                    }
                    break;
                case ".jpg":
                case ".jpeg":
                case ".jpe":
                case ".jfif":
                    decoded = UltraHdrJpegCodec.TryDecodeToFp16PipelineSrgb(filePath, out width, out height, out pixels);
                    break;
                case ".jxr":
                case ".wdp":
                case ".hdp":
                    decoded = HdrJxrCodec.TryDecodeToFp16PipelineSrgb(filePath, HdrPreviewManager.GetActiveSdrWhiteNits(), out width, out height, out pixels);
                    break;
                case ".exr":
                    decoded = HdrExrCodec.TryDecodeToFp16PipelineSrgb(filePath, out width, out height, out pixels);
                    break;
            }

            if (!decoded || pixels == null || width <= 0 || height <= 0)
                return null;

            var props = new BitmapProperties(
                new PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
                96.0f,
                96.0f);

            fixed (Half* ptr = pixels)
            {
                return devices.DeviceContext.CreateBitmap(
                    new SizeI(width, height),
                    (IntPtr)ptr,
                    width * 8,
                    props);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPngRead] Failed to load '{filePath}': {ex.Message}");
            return null;
        }
    }
}
