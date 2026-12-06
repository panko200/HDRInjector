using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using HDRInjector.FileSource;
using HDRInjector.Models;
using HDRInjector.Patches;
using HDRInjector.Settings;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace HDRInjector.FileWriter;

/// <summary>
/// HDRタイムライン (R16G16B16A16_Float) を HDR→SDR トーンマップして
/// 標準 Rec.709 8bit H.264 + AAC の MP4 ファイルへ書き出すビデオライター。
/// </summary>
public sealed class SdrToneMappedVideoFileWriter : IVideoFileWriter3, IVideoFileWriter2, IVideoFileWriter, IDisposable
{
    private readonly string outputPath;
    private readonly VideoInfo videoInfo;
    private readonly SdrToneMappedWriterSettings settings;

    private Process? videoProcess;
    private Stream? videoStream;
    private Process? audioProcess;
    private Stream? audioStream;

    private readonly string videoTempPath;
    private readonly string audioTempPath;
    private string videoError = "[HDRInjector][SDRWriter] FFmpeg video error: ";
    private string audioError = "[HDRInjector][SDRWriter] FFmpeg audio error: ";

    private SdrExportGpuConverter? gpuConverter;
    private ID3D11Texture2D? cpuFallbackStaging;
    private byte[]? rgbaBuffer;
    private int lastWidth;
    private int lastHeight;
    private bool started;
    private bool disposed;

    public VideoFileWriterSupportedStreams SupportedStreams =>
        VideoFileWriterSupportedStreams.Video | VideoFileWriterSupportedStreams.Audio;

    public bool IsGpuFrameSupported => true;

    public SdrToneMappedVideoFileWriter(string outputPath, VideoInfo videoInfo, SdrToneMappedWriterSettings settings)
    {
        this.outputPath = outputPath;
        this.videoInfo = videoInfo;
        this.settings = settings;

        videoTempPath = outputPath + ".sdrvideo.mp4.tmp";
        audioTempPath = outputPath + ".sdraudio.mp4.tmp";

        StartProcesses();
    }

    private void StartProcesses()
    {
        string ffmpeg = FfmpegLocator.FindFfmpeg();
        string size = $"{videoInfo.Width}x{videoInfo.Height}";
        string fps = Math.Max(1, videoInfo.FPS).ToString();

        string encoder = SelectH264Encoder(
            ffmpeg,
            settings.EncoderPreset,
            settings.Qp,
            videoInfo.Width,
            videoInfo.Height,
            videoInfo.FPS,
            out string encoderArgs,
            out string encoderPixFmt);

        string videoArgs =
            $"-y -f rawvideo -pix_fmt rgba -s {size} -r {fps} -i - " +
            $"-vf \"scale=in_range=full:out_color_matrix=bt709:out_range=tv,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=tv\" " +
            $"{encoderArgs} -pix_fmt {encoderPixFmt} " +
            "-color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709 " +
            "-bsf:v h264_metadata=video_full_range_flag=0:colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1 " +
            $"-an -f mp4 \"{videoTempPath}\"";

        Debug.WriteLine($"[HDRInjector][SDRWriter] Selected encoder={encoder}, preset={settings.EncoderPreset}, qp={settings.Qp}");
        videoProcess = StartProcess(ffmpeg, videoArgs, line => videoError += line + Environment.NewLine, out videoStream);

        int audioBitrate = Math.Clamp(settings.AudioBitrateKbps, 32, 576);
        string audioArgs =
            $"-y -f f32le -ar {Math.Max(1, videoInfo.Hz)} -ac 2 -i - " +
            $"-vn -c:a aac -b:a {audioBitrate}k -f mp4 " +
            $"\"{audioTempPath}\"";
        audioProcess = StartProcess(ffmpeg, audioArgs, line => audioError += line + Environment.NewLine, out audioStream);

        started = videoProcess != null && audioProcess != null && videoStream != null && audioStream != null;
        if (!started)
            throw new InvalidOperationException("SDR動画出力用のFFmpegプロセスを起動できませんでした。");
    }

    private static string SelectH264Encoder(
        string ffmpeg,
        string preset,
        int qp,
        int width,
        int height,
        int fps,
        out string encoderArgs,
        out string encoderPixFmt)
    {
        string safePreset = string.IsNullOrWhiteSpace(preset) ? "p5" : preset;
        string amfQuality = safePreset switch
        {
            "p1" or "p2" or "p3" => "speed",
            "p6" or "p7" => "quality",
            _ => "balanced",
        };
        string x264Preset = safePreset switch
        {
            "p1" => "ultrafast",
            "p2" => "veryfast",
            "p3" => "faster",
            "p4" => "fast",
            "p5" => "medium",
            "p6" => "slow",
            "p7" => "slower",
            _ => "medium",
        };
        int mfQuality = Math.Clamp(100 - (qp - 10) * 2, 40, 100);
        int openH264Kbps = Math.Clamp((42 - qp) * 800, 3000, 45000);

        string available = GetAvailableH264Encoders(ffmpeg);
        var candidates = new[]
        {
            (name: "h264_nvenc", pixFmt: "yuv420p", args: $"-c:v h264_nvenc -profile:v high -preset {safePreset} -rc constqp -qp {qp}"),
            (name: "h264_amf", pixFmt: "yuv420p", args: $"-c:v h264_amf -profile:v high -quality {amfQuality} -rc cqp -qp_i {qp} -qp_p {qp}"),
            (name: "h264_qsv", pixFmt: "nv12", args: $"-c:v h264_qsv -profile:v high -global_quality {qp}"),
            (name: "libx264", pixFmt: "yuv420p", args: $"-c:v libx264 -profile:v high -preset {x264Preset} -crf {qp}"),
            (name: "h264_mf", pixFmt: "nv12", args: $"-c:v h264_mf -rate_control quality -quality {mfQuality}"),
            (name: "libopenh264", pixFmt: "yuv420p", args: $"-c:v libopenh264 -b:v {openH264Kbps}k"),
        };

        var failures = new List<string>();
        foreach (var c in candidates)
        {
            if (!available.Contains(c.name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ProbeH264Encoder(ffmpeg, c.name, c.pixFmt, c.args, width, height, fps, out string detail))
            {
                encoderArgs = c.args;
                encoderPixFmt = c.pixFmt;
                return c.name;
            }
            failures.Add($"{c.name}: {detail}");
        }

        throw new InvalidOperationException(
            "SDR動画出力に使用できるH.264エンコーダーが見つかりませんでした。\n" +
            $"検出されたエンコーダー: {available}\n" +
            $"プローブ詳細: {(failures.Count == 0 ? "(none)" : string.Join(" | ", failures))}");
    }

    private static string GetAvailableH264Encoders(string ffmpeg)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = "-hide_banner -encoders",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process == null) return string.Empty;
            string output = process.StandardOutput.ReadToEnd() + Environment.NewLine + process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            return output;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool ProbeH264Encoder(
        string ffmpeg,
        string encoder,
        string pixFmt,
        string encoderArgs,
        int width,
        int height,
        int fps,
        out string detail)
    {
        detail = string.Empty;
        try
        {
            int w = Math.Max(16, (width + 1) & ~1);
            int h = Math.Max(16, (height + 1) & ~1);
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-hide_banner -loglevel error -f lavfi -i nullsrc=s={w}x{h}:r={Math.Max(1, fps)},format={pixFmt} " +
                            $"-frames:v 1 -pix_fmt {pixFmt} {encoderArgs} -f null -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process == null)
            {
                detail = "start failed";
                return false;
            }
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(10000);
            if (process.HasExited && process.ExitCode == 0)
                return true;
            detail = string.IsNullOrWhiteSpace(stderr) ? $"exit={process.ExitCode}" : stderr.Trim();
            return false;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
    }

    public void WriteVideo(ID2D1Bitmap1 frame)
    {
        if (disposed) throw new ObjectDisposedException(nameof(SdrToneMappedVideoFileWriter));
        if (!started || videoStream == null) throw new InvalidOperationException("SDR動画Writerが開始されていません。");

        using var surface = frame.Surface;
        using var source = surface.QueryInterface<ID3D11Texture2D>();
        var desc = source.Description;
        if (desc.Format != Format.R16G16B16A16_Float)
            throw new InvalidOperationException($"HDR→SDR変換にはFP16フレームが必要ですが、実際のフォーマットは {desc.Format} です。");

        EnsureBuffers(desc.Width, desc.Height);

        var globalSettings = HdrInjectorSettings.Default;
        float sdrWhiteScale = HdrPreviewManager.GetActiveSdrWhiteScale();
        var op = globalSettings.SdrToneMapOperator;
        float peakNits = (float)globalSettings.SdrToneMapPeakNits;
        float exposureEv = (float)globalSettings.SdrToneMapExposureEv;

        try
        {
            gpuConverter ??= new SdrExportGpuConverter(source.Device);
            gpuConverter.ConvertToRgba8(
                source,
                sdrWhiteScale,
                op,
                peakNits,
                exposureEv,
                preserveAlpha: false,
                premultiplyOut: false,
                rgbaBuffer!);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][SDRWriter] GPU convert failed; falling back to CPU: {ex.Message}");
            ConvertFrameCpuFallback(source, desc, sdrWhiteScale, op, peakNits, exposureEv);
        }

        videoStream.Write(rgbaBuffer!, 0, rgbaBuffer!.Length);
    }

    public void WriteVideo(byte[] frame)
    {
        throw new NotSupportedException("SDR tone-mapped writer requires the GPU/FP16 frame path (IVideoFileWriter3).");
    }

    public void WriteAudio(float[] samples)
    {
        if (disposed) throw new ObjectDisposedException(nameof(SdrToneMappedVideoFileWriter));
        if (!started || audioStream == null || samples.Length == 0)
            return;

        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(samples.AsSpan());
        audioStream.Write(bytes);
    }

    private void EnsureBuffers(int width, int height)
    {
        if (rgbaBuffer != null && lastWidth == width && lastHeight == height)
            return;

        lastWidth = width;
        lastHeight = height;
        rgbaBuffer = new byte[width * height * 4];
        cpuFallbackStaging?.Dispose();
        cpuFallbackStaging = null;
    }

    private void ConvertFrameCpuFallback(
        ID3D11Texture2D source,
        Texture2DDescription desc,
        float sdrWhiteScale,
        SdrToneMapOperator op,
        float peakNits,
        float exposureEv)
    {
        if (cpuFallbackStaging == null)
        {
            var stDesc = desc;
            stDesc.Usage = ResourceUsage.Staging;
            stDesc.BindFlags = BindFlags.None;
            stDesc.CPUAccessFlags = CpuAccessFlags.Read;
            stDesc.MiscFlags = ResourceOptionFlags.None;
            cpuFallbackStaging = source.Device.CreateTexture2D(stDesc);
        }

        var ctx = source.Device.ImmediateContext;
        ctx.CopyResource(cpuFallbackStaging, source);
        var mapped = ctx.Map(cpuFallbackStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            HdrColorMath.ConvertFp16BufferToSdrRgba8(
                mapped.DataPointer,
                mapped.RowPitch,
                desc.Width,
                desc.Height,
                includeAlpha: false,
                premultiplyOutput: false,
                sdrWhiteScale,
                op,
                peakNits,
                exposureEv,
                rgbaBuffer!);
        }
        finally
        {
            ctx.Unmap(cpuFallbackStaging, 0);
        }
    }

    private static Process? StartProcess(string fileName, string arguments, Action<string>? errorHandler, out Stream? stdin)
    {
        stdin = null;
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        var process = Process.Start(psi);
        if (process == null) return null;
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                errorHandler?.Invoke(e.Data);
        };
        process.BeginErrorReadLine();
        stdin = process.StandardInput.BaseStream;
        return process;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        HdrExportRenderTargetPatch.EndExport();

        try
        {
            try { videoStream?.Flush(); } catch { }
            try { audioStream?.Flush(); } catch { }
            try { videoStream?.Dispose(); } catch { }
            try { audioStream?.Dispose(); } catch { }
            videoStream = null;
            audioStream = null;

            if (videoProcess != null && !videoProcess.WaitForExit(30_000))
            {
                try { videoProcess.Kill(entireProcessTree: true); } catch { }
            }
            if (audioProcess != null && !audioProcess.WaitForExit(30_000))
            {
                try { audioProcess.Kill(entireProcessTree: true); } catch { }
            }

            if (videoProcess == null || !videoProcess.HasExited || videoProcess.ExitCode != 0 || !File.Exists(videoTempPath))
            {
                throw new InvalidOperationException(
                    $"SDR動画のH.264エンコードに失敗しました。(exit={videoProcess?.ExitCode})" +
                    Environment.NewLine + videoError);
            }

            if (audioProcess != null && audioProcess.HasExited && audioProcess.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"SDR動画の音声エンコードに失敗しました。(exit={audioProcess.ExitCode})" +
                    Environment.NewLine + audioError);
            }

            string ffmpeg = FfmpegLocator.FindFfmpeg();
            string muxError = "[HDRInjector][SDRWriter] FFmpeg mux error: ";
            bool hasAudio = File.Exists(audioTempPath) && new FileInfo(audioTempPath).Length > 0;
            string muxArgs = hasAudio
                ? $"-y -i \"{videoTempPath}\" -i \"{audioTempPath}\" -map 0:v:0 -map 1:a:0 -c:v copy -c:a copy -movflags +faststart \"{outputPath}\""
                : $"-y -i \"{videoTempPath}\" -map 0:v:0 -c:v copy -movflags +faststart \"{outputPath}\"";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = muxArgs,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            using var muxProcess = Process.Start(psi);
            if (muxProcess != null)
            {
                muxProcess.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                        muxError += e.Data + Environment.NewLine;
                };
                muxProcess.BeginErrorReadLine();
                muxProcess.WaitForExit();
                if (muxProcess.ExitCode != 0)
                    throw new InvalidOperationException($"SDR動画のMP4 muxに失敗しました。(exit={muxProcess.ExitCode})" + Environment.NewLine + muxError);
            }

            Debug.WriteLine($"[HDRInjector][SDRWriter] Output completed: {outputPath}");
        }
        finally
        {
            try { videoProcess?.Dispose(); } catch { }
            try { audioProcess?.Dispose(); } catch { }
            try { gpuConverter?.Dispose(); } catch { }
            try { cpuFallbackStaging?.Dispose(); } catch { }
            try { if (File.Exists(videoTempPath)) File.Delete(videoTempPath); } catch { }
            try { if (File.Exists(audioTempPath)) File.Delete(audioTempPath); } catch { }
        }
    }
}
