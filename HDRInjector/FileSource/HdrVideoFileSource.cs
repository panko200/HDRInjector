using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
using HDRInjector.Effects;
using HDRInjector.Settings;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace HDRInjector.FileSource;

/// <summary>
/// 10bit HDR 動画 (HDR10 PQ / HLG / AV1) をデコードし、
/// パイプライン sRGB (R16G16B16A16_Float) として出力するビデオファイルソース。
/// 遅延初期化・キャッシュ統合・時刻ベースシークにより終盤編集でも高速に動作する。
/// </summary>
public class HdrVideoFileSource : IVideoFileSource, IDisposable
{
    private const int MaxLegacyFrameCacheCount = 8;

    private readonly IGraphicsDevicesAndContext devices;
    private readonly string filePath;
    private readonly HdrInfo hdrInfo;
    private readonly DisposeCollector disposer = new();
    private readonly bool ownsDevicesContext;
    private readonly object updateLock = new();

    private ID2D1Bitmap? placeholderBitmap;
    private ID2D1Bitmap? outputBitmap;
    private bool outputBitmapOwnedByGpuDecoder;
    private HdrColorConvertCustomEffect? colorConvertEffect;
    private AffineTransform2D transformEffect = null!;
    private ID2D1Image effectOutput = null!;

    private FfmpegNativeGpuDecoder? nativeGpuDecoder;
    private bool decoderInitAttempted;
    private bool gpuDecodeActive;

    // Legacy subprocess fallback state
    private Process? ffmpegProcess;
    private Stream? ffmpegStdout;
    private readonly Dictionary<int, byte[]> frameCache = new();
    private readonly Queue<int> frameCacheOrder = new();
    private int lastLegacyFrameIndex = -1;
    private int legacyLastUploadedFrame = -1;
    private bool useD3D11HardwareDecode;
    private bool hardwareFallbackAttempted;

    private readonly int width;
    private readonly int height;
    private readonly double fps;
    private readonly TimeSpan duration;
    private const int BytesPerPixel = 8; // RGBA64
    private bool disposedValue;

    public TimeSpan Duration => duration;
    public ID2D1Image Output => effectOutput;

    public HdrVideoFileSource(IGraphicsDevicesAndContext devices, string filePath, HdrInfo hdrInfo, bool ownsDevicesContext = false)
        : this(devices, filePath, HdrVideoFileSourcePlugin.ProbeVideoCached(filePath)
            ?? new CachedVideoProbeInfo(hdrInfo, 1920, 1080, 30.0, TimeSpan.FromSeconds(10), string.Empty, 0, 1, 1000000, 0.0),
            ownsDevicesContext)
    {
    }

    public HdrVideoFileSource(IGraphicsDevicesAndContext devices, string filePath, CachedVideoProbeInfo probe, bool ownsDevicesContext = false)
    {
        this.devices = devices;
        this.filePath = filePath;
        this.hdrInfo = probe.HdrInfo ?? new HdrInfo
        {
            TransferFunction = HdrTransferFunction.Pq,
            ColorSpace = HdrColorSpace.Bt2020Nc,
            ColorPrimaries = HdrColorPrimaries.Bt2020,
            ColorRange = HdrColorRange.Limited,
        };
        this.ownsDevicesContext = ownsDevicesContext;

        width = Math.Max(1, probe.Width);
        height = Math.Max(1, probe.Height);
        fps = probe.Fps > 0.1 && double.IsFinite(probe.Fps) ? probe.Fps : 30.0;
        duration = probe.Duration > TimeSpan.Zero ? probe.Duration : TimeSpan.FromSeconds(10);

        InitializeEffectChain();
    }

    private void InitializeEffectChain()
    {
        var dc = devices.DeviceContext;

        // Lightweight 1x1 placeholder so Output is immediately valid without allocating a full-res bitmap upfront.
        var props = new BitmapProperties(
            new PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
            96.0f,
            96.0f);
        placeholderBitmap = dc.CreateBitmap(new SizeI(1, 1), IntPtr.Zero, 0, props);
        disposer.Collect(placeholderBitmap);

        transformEffect = new AffineTransform2D(dc);
        transformEffect.SetInput(0, placeholderBitmap, (RawBool)true);
        transformEffect.TransformMatrix = Matrix3x2.CreateTranslation(-width / 2.0f, -height / 2.0f);
        disposer.Collect(transformEffect);

        effectOutput = transformEffect.Output;
        disposer.Collect(effectOutput);
    }

    private void EnsureDecoderInitialized()
    {
        if (decoderInitAttempted)
            return;
        decoderInitAttempted = true;

        try
        {
            if (FfmpegNativeGpuDecoder.TryCreate(filePath, devices.D3D.Device.NativePointer, devices.DeviceContext, hdrInfo, fps, out var decoder))
            {
                nativeGpuDecoder = decoder;
                gpuDecodeActive = true;
            }
            else
            {
                Debug.WriteLine("[HDRInjector][GPU] Native GPU decoder unavailable; falling back to subprocess path.");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][GPU] Decoder init failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Update(TimeSpan time)
    {
        if (disposedValue)
            return;

        lock (updateLock)
        {
            if (disposedValue)
                return;

            EnsureDecoderInitialized();

            if (gpuDecodeActive && nativeGpuDecoder != null)
            {
                try
                {
                    nativeGpuDecoder.UpdateSdrWhiteNits(HdrPreviewManager.GetActiveSdrWhiteNits());
                    nativeGpuDecoder.UpdateColorRange(HdrInjectorSettings.Default.ResolveEffectiveFullRange(hdrInfo));

                    if (nativeGpuDecoder.TryGetFrameAtTime(time.TotalSeconds, out var gpuBitmap, out string reason)
                        && gpuBitmap != null)
                    {
                        outputBitmap = gpuBitmap;
                        outputBitmapOwnedByGpuDecoder = true;
                        transformEffect.SetInput(0, outputBitmap, (RawBool)true);
                        return;
                    }

                    Debug.WriteLine($"[HDRInjector][HDRGPU] Decode miss t={time.TotalSeconds:F3}s reason={reason}");
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[HDRInjector][GPU] Update error: {ex.GetType().Name}: {ex.Message}");
                    gpuDecodeActive = false;
                    transformEffect.SetInput(0, placeholderBitmap, (RawBool)true);
                    outputBitmap = null;
                    outputBitmapOwnedByGpuDecoder = false;
                    nativeGpuDecoder?.Dispose();
                    nativeGpuDecoder = null;
                }
            }

            UpdateLegacySubprocess(time);
        }
    }

    private void UpdateLegacySubprocess(TimeSpan time)
    {
        int frameIndex = GetFrameIndex(time);
        if (frameIndex == legacyLastUploadedFrame && outputBitmap != null && colorConvertEffect != null)
        {
            colorConvertEffect.SdrNits = HdrPreviewManager.GetActiveSdrWhiteNits();
            return;
        }

        EnsureLegacyPipelineResources();
        EnsureFfmpegProcess();
        if (ffmpegProcess == null || ffmpegProcess.HasExited || ffmpegStdout == null)
            return;

        try
        {
            byte[]? frameData = DecodeLegacyFrame(frameIndex);
            if (frameData == null)
                return;

            UploadLegacyFrame(frameData);
            legacyLastUploadedFrame = frameIndex;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HDR] Legacy update error: {ex.Message}");
        }
    }

    private void EnsureLegacyPipelineResources()
    {
        if (colorConvertEffect != null)
            return;

        var convertMode = hdrInfo.TransferFunction == HdrTransferFunction.Pq
            ? HdrConvertMode.PqToPipelineSrgb
            : HdrConvertMode.HlgToPipelineSrgb;

        colorConvertEffect = new HdrColorConvertCustomEffect(devices)
        {
            Mode = convertMode,
            TargetNits = 1000.0f,
            SdrNits = HdrPreviewManager.GetActiveSdrWhiteNits(),
            ConvertGamut = hdrInfo.ColorPrimaries == HdrColorPrimaries.Bt2020
        };
        disposer.Collect(colorConvertEffect);
    }

    private void EnsureFfmpegProcess()
    {
        if (ffmpegProcess != null && !ffmpegProcess.HasExited)
            return;

        StartFfmpegProcess(seekTime: null);
    }

    private void StartFfmpegProcess(double? seekTime)
    {
        try { ffmpegProcess?.Kill(); } catch { }
        try { ffmpegProcess?.Dispose(); } catch { }
        try { ffmpegStdout?.Dispose(); } catch { }
        ffmpegProcess = null;
        ffmpegStdout = null;

        try
        {
            string ffmpegPath = FfmpegLocator.FindFfmpeg();
            string seek = seekTime.HasValue ? $"-ss {seekTime.Value.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)} " : string.Empty;
            bool forceLimitedOnFull = hdrInfo.ColorRange == HdrColorRange.Full && !HdrInjectorSettings.Default.ResolveEffectiveFullRange(hdrInfo);
            string rangePrefix = forceLimitedOnFull ? "setparams=range=tv," : string.Empty;
            string args = useD3D11HardwareDecode
                ? $"{seek}-hide_banner -hwaccel d3d11va -hwaccel_output_format d3d11 -i \"{filePath}\" -vf \"hwdownload,{rangePrefix}format=rgba64le\" -f rawvideo -pix_fmt rgba64le -v quiet -"
                : forceLimitedOnFull
                    ? $"{seek}-hide_banner -i \"{filePath}\" -vf \"setparams=range=tv\" -f rawvideo -pix_fmt rgba64le -v quiet -"
                    : $"{seek}-hide_banner -i \"{filePath}\" -f rawvideo -pix_fmt rgba64le -v quiet -";

            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            ffmpegProcess = Process.Start(startInfo);
            if (ffmpegProcess != null)
            {
                ffmpegProcess.BeginErrorReadLine();
                ffmpegStdout = ffmpegProcess.StandardOutput.BaseStream;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HDR] FFmpeg start failed: {ex.Message}");
        }
    }

    private byte[]? DecodeLegacyFrame(int frameIndex)
    {
        if (frameCache.TryGetValue(frameIndex, out var cached))
            return cached;

        if (frameIndex != lastLegacyFrameIndex + 1)
        {
            StartFfmpegProcess(frameIndex / fps);
        }

        if (ffmpegStdout == null)
            return null;

        int frameSize = width * height * BytesPerPixel;
        byte[] frameData = new byte[frameSize];

        int totalRead = 0;
        while (totalRead < frameSize)
        {
            int read = ffmpegStdout.Read(frameData, totalRead, frameSize - totalRead);
            if (read <= 0)
            {
                if (useD3D11HardwareDecode && !hardwareFallbackAttempted)
                {
                    hardwareFallbackAttempted = true;
                    useD3D11HardwareDecode = false;
                    StartFfmpegProcess(frameIndex / fps);
                    return DecodeLegacyFrame(frameIndex);
                }
                return null;
            }
            totalRead += read;
        }

        lastLegacyFrameIndex = frameIndex;
        frameCache[frameIndex] = frameData;
        frameCacheOrder.Enqueue(frameIndex);
        while (frameCacheOrder.Count > MaxLegacyFrameCacheCount)
        {
            int oldIdx = frameCacheOrder.Dequeue();
            frameCache.Remove(oldIdx);
        }

        return frameData;
    }

    private unsafe void UploadLegacyFrame(byte[] frameData)
    {
        var props = new BitmapProperties(
            new PixelFormat(Format.R16G16B16A16_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96.0f,
            96.0f);

        if (outputBitmap == null || outputBitmapOwnedByGpuDecoder)
        {
            outputBitmap = devices.DeviceContext.CreateBitmap(new SizeI(width, height), IntPtr.Zero, 0, props);
            outputBitmapOwnedByGpuDecoder = false;
        }

        var gch = GCHandle.Alloc(frameData, GCHandleType.Pinned);
        try
        {
            outputBitmap.CopyFromMemory(gch.AddrOfPinnedObject(), width * BytesPerPixel);
        }
        finally
        {
            gch.Free();
        }

        colorConvertEffect!.SdrNits = HdrPreviewManager.GetActiveSdrWhiteNits();
        colorConvertEffect.SetInput(0, outputBitmap, (RawBool)true);
        transformEffect.SetInput(0, colorConvertEffect.Output, (RawBool)true);
    }

    public int GetFrameIndex(TimeSpan time)
    {
        int idx = (int)Math.Floor(time.TotalSeconds * fps);
        return idx < 0 ? 0 : idx;
    }

    public void Dispose()
    {
        if (disposedValue)
            return;

        lock (updateLock)
        {
            if (disposedValue)
                return;
            disposedValue = true;

            try { transformEffect?.SetInput(0, null, (RawBool)true); } catch { }
            try { colorConvertEffect?.SetInput(0, null, (RawBool)true); } catch { }

            gpuDecodeActive = false;
            nativeGpuDecoder?.Dispose();
            nativeGpuDecoder = null;

            try { ffmpegProcess?.Kill(); } catch { }
            try { ffmpegProcess?.Dispose(); } catch { }
            try { ffmpegStdout?.Dispose(); } catch { }
            ffmpegProcess = null;
            ffmpegStdout = null;

            if (!outputBitmapOwnedByGpuDecoder)
            {
                try { outputBitmap?.Dispose(); } catch { }
            }
            outputBitmap = null;
            outputBitmapOwnedByGpuDecoder = false;

            disposer.Dispose();
            frameCache.Clear();
            frameCacheOrder.Clear();

            if (ownsDevicesContext)
            {
                try { devices.Dispose(); } catch { }
            }
        }
    }
}
