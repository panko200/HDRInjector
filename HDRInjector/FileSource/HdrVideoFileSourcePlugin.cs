using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using HDRInjector.Settings;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace HDRInjector.FileSource;

/// <summary>
/// HDR 動画 (HDR10 PQ / HLG / AV1 HDR) を検出し、HdrVideoFileSource を作成するプラグイン。
/// FFprobe の結果をファイル更新日時・サイズでキャッシュし、重複プロセス起動を防ぐ。
/// </summary>
public class HdrVideoFileSourcePlugin : IVideoFileSourcePlugin
{
    public string Name => "HDR 動画読み込み (10bit HDR10 / HLG / AV1)";

    private readonly record struct CacheEntry(DateTime LastWriteTimeUtc, long Length, CachedVideoProbeInfo Info);
    private static readonly ConcurrentDictionary<string, CacheEntry> ProbeCache =
        new(StringComparer.OrdinalIgnoreCase);

    public IVideoFileSource? CreateVideoFileSource(IGraphicsDevicesAndContext devices, string filePath)
    {
        if (!HdrInjectorSettings.Default.EnableHdr)
            return null;

        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return null;

        var probe = ProbeVideoCached(filePath);
        if (probe == null || !probe.HdrInfo.HasValue)
            return null;

        return new HdrVideoFileSource(devices, filePath, probe);
    }

    public static HdrInfo? DetectHdrMetadata(string filePath)
    {
        return ProbeVideoCached(filePath)?.HdrInfo;
    }

    public static CachedVideoProbeInfo? ProbeVideoCached(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            string fullPath = Path.GetFullPath(filePath);
            var fi = new FileInfo(fullPath);
            DateTime mtime = fi.LastWriteTimeUtc;
            long len = fi.Length;

            if (ProbeCache.TryGetValue(fullPath, out var cached)
                && cached.LastWriteTimeUtc == mtime
                && cached.Length == len)
            {
                return cached.Info;
            }

            var probed = RunProbeVideo(fullPath);
            if (probed != null)
            {
                ProbeCache[fullPath] = new CacheEntry(mtime, len, probed);
            }
            return probed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPlugin] ProbeVideoCached failed: {ex.Message}");
            return null;
        }
    }

    private static CachedVideoProbeInfo? RunProbeVideo(string filePath)
    {
        string? ffprobePath = FfmpegLocator.FindFfprobe();
        if (string.IsNullOrWhiteSpace(ffprobePath))
            return null;

        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            Arguments = $"-v quiet -print_format json -select_streams v:0 -show_entries stream=index,codec_name,codec_type,width,height,r_frame_rate,avg_frame_rate,nb_frames,duration,time_base,start_time,color_transfer,color_primaries,color_space,color_range,pix_fmt,side_data_list:format=duration,start_time \"{filePath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(startInfo);
        if (process == null)
            return null;

        string json = process.StandardOutput.ReadToEnd();
        process.WaitForExit(5000);
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            return null;

        string? frameJson = null;
        var parsed = ParseProbeJson(json, frameJson);
        if (parsed != null && parsed.ShouldProbeFirstFrameForHdr)
        {
            frameJson = RunFirstFrameProbe(ffprobePath, filePath);
            if (!string.IsNullOrWhiteSpace(frameJson))
                parsed = ParseProbeJson(json, frameJson) ?? parsed;
        }

        return parsed;
    }

    private static string? RunFirstFrameProbe(string ffprobePath, string filePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobePath,
                Arguments = $"-v quiet -print_format json -select_streams v:0 -read_intervals %+#1 -show_frames -show_entries frame=color_transfer,color_primaries,color_space,color_range,side_data_list \"{filePath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    internal static CachedVideoProbeInfo? ParseProbeJson(string streamJson, string? frameJson = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(streamJson);
            var root = doc.RootElement;

            if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0)
                return null;

            JsonElement videoStream = default;
            bool foundVideo = false;
            foreach (var s in streams.EnumerateArray())
            {
                string? codecType = GetJsonString(s, "codec_type");
                if (string.IsNullOrEmpty(codecType) || string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                {
                    videoStream = s;
                    foundVideo = true;
                    break;
                }
            }
            if (!foundVideo)
                return null;

            int streamIndex = GetJsonInt(videoStream, "index") ?? 0;
            string codecName = GetJsonString(videoStream, "codec_name") ?? string.Empty;
            string pixFmt = GetJsonString(videoStream, "pix_fmt") ?? string.Empty;
            int width = GetJsonInt(videoStream, "width") ?? 1920;
            int height = GetJsonInt(videoStream, "height") ?? 1080;

            double avgFps = ParseRate(GetJsonString(videoStream, "avg_frame_rate"));
            double rFps = ParseRate(GetJsonString(videoStream, "r_frame_rate"));
            double fps = (avgFps > 0.1 && avgFps <= 1000.0) ? avgFps
                       : (rFps > 0.1 && rFps <= 1000.0) ? rFps
                       : 30.0;

            var (tbNum, tbDen) = ParseTimeBase(GetJsonString(videoStream, "time_base"));

            double? streamDuration = GetJsonDouble(videoStream, "duration");
            double? formatDuration = root.TryGetProperty("format", out var fmtElem)
                ? GetJsonDouble(fmtElem, "duration")
                : null;
            int? nbFrames = GetJsonInt(videoStream, "nb_frames");

            double durSec = streamDuration ?? formatDuration ?? (nbFrames.HasValue && fps > 0 ? nbFrames.Value / fps : 10.0);
            if (durSec <= 0 || !double.IsFinite(durSec))
                durSec = 10.0;

            double startTimeSec = GetJsonDouble(videoStream, "start_time")
                               ?? (root.TryGetProperty("format", out var fmtElem2) ? GetJsonDouble(fmtElem2, "start_time") : null)
                               ?? 0.0;

            string transferStr = GetJsonString(videoStream, "color_transfer") ?? string.Empty;
            string primariesStr = GetJsonString(videoStream, "color_primaries") ?? string.Empty;
            string colorSpaceStr = GetJsonString(videoStream, "color_space") ?? string.Empty;
            string colorRangeStr = GetJsonString(videoStream, "color_range") ?? string.Empty;
            bool hasHdrSideData = HasHdrSideData(videoStream);

            if (!string.IsNullOrWhiteSpace(frameJson))
            {
                try
                {
                    using var fdoc = JsonDocument.Parse(frameJson);
                    if (fdoc.RootElement.TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.Array && frames.GetArrayLength() > 0)
                    {
                        var f0 = frames[0];
                        if (IsUnsetColorValue(transferStr))
                            transferStr = GetJsonString(f0, "color_transfer") ?? transferStr;
                        if (IsUnsetColorValue(primariesStr))
                            primariesStr = GetJsonString(f0, "color_primaries") ?? primariesStr;
                        if (IsUnsetColorValue(colorSpaceStr))
                            colorSpaceStr = GetJsonString(f0, "color_space") ?? colorSpaceStr;
                        if (IsUnsetColorValue(colorRangeStr))
                            colorRangeStr = GetJsonString(f0, "color_range") ?? colorRangeStr;
                        if (!hasHdrSideData)
                            hasHdrSideData = HasHdrSideData(f0);
                    }
                }
                catch { }
            }

            HdrTransferFunction transfer = ParseTransfer(transferStr);
            if (transfer == HdrTransferFunction.Unknown && hasHdrSideData)
                transfer = HdrTransferFunction.Pq;

            bool is10BitOrMore = pixFmt.Contains("10", StringComparison.OrdinalIgnoreCase)
                              || pixFmt.Contains("12", StringComparison.OrdinalIgnoreCase)
                              || pixFmt.Contains("p010", StringComparison.OrdinalIgnoreCase);

            bool shouldProbeFrame = string.IsNullOrWhiteSpace(frameJson)
                && transfer == HdrTransferFunction.Unknown
                && (string.Equals(codecName, "av1", StringComparison.OrdinalIgnoreCase) || is10BitOrMore);

            HdrInfo? hdrInfo = null;
            if (transfer != HdrTransferFunction.Unknown)
            {
                hdrInfo = new HdrInfo
                {
                    TransferFunction = transfer,
                    ColorSpace = ParseColorSpace(colorSpaceStr),
                    ColorPrimaries = ParseColorPrimaries(primariesStr),
                    ColorRange = ParseColorRange(colorRangeStr),
                };
            }

            return new CachedVideoProbeInfo(
                hdrInfo,
                width,
                height,
                fps,
                TimeSpan.FromSeconds(durSec),
                codecName,
                streamIndex,
                tbNum,
                tbDen,
                startTimeSec,
                shouldProbeFrame);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPlugin] ParseProbeJson failed: {ex.Message}");
            return null;
        }
    }

    private static bool IsUnsetColorValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            || string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "reserved", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasHdrSideData(JsonElement element)
    {
        if (!element.TryGetProperty("side_data_list", out var list) || list.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in list.EnumerateArray())
        {
            string? sdType = GetJsonString(item, "side_data_type");
            if (string.IsNullOrEmpty(sdType))
                continue;
            if (sdType.Contains("Mastering display", StringComparison.OrdinalIgnoreCase)
                || sdType.Contains("Content light level", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static HdrTransferFunction ParseTransfer(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return HdrTransferFunction.Unknown;
        if (string.Equals(value, "smpte2084", StringComparison.OrdinalIgnoreCase))
            return HdrTransferFunction.Pq;
        if (string.Equals(value, "arib-std-b67", StringComparison.OrdinalIgnoreCase))
            return HdrTransferFunction.Hlg;
        return HdrTransferFunction.Unknown;
    }

    private static HdrColorSpace ParseColorSpace(string? value)
    {
        if (string.Equals(value, "bt2020c", StringComparison.OrdinalIgnoreCase))
            return HdrColorSpace.Bt2020C;
        return HdrColorSpace.Bt2020Nc;
    }

    private static HdrColorPrimaries ParseColorPrimaries(string? value)
    {
        if (string.Equals(value, "smpte432", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "smpte431", StringComparison.OrdinalIgnoreCase))
            return HdrColorPrimaries.DisplayP3;
        if (string.Equals(value, "bt709", StringComparison.OrdinalIgnoreCase))
            return HdrColorPrimaries.Bt709;
        return HdrColorPrimaries.Bt2020;
    }

    private static HdrColorRange ParseColorRange(string? value)
    {
        if (string.Equals(value, "pc", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "jpeg", StringComparison.OrdinalIgnoreCase))
            return HdrColorRange.Full;
        return HdrColorRange.Limited;
    }

    private static string? GetJsonString(JsonElement element, string propName)
    {
        if (!element.TryGetProperty(propName, out var prop))
            return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    private static int? GetJsonInt(JsonElement element, string propName)
    {
        if (!element.TryGetProperty(propName, out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int val))
            return val;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sVal))
            return sVal;
        return null;
    }

    private static double? GetJsonDouble(JsonElement element, string propName)
    {
        if (!element.TryGetProperty(propName, out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double val))
            return val;
        if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sVal))
            return sVal;
        return null;
    }

    private static double ParseRate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return -1;
        int slash = token.IndexOf('/');
        if (slash > 0)
        {
            if (double.TryParse(token[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                && double.TryParse(token[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
                && Math.Abs(den) > double.Epsilon)
            {
                return num / den;
            }
            return -1;
        }
        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ? val : -1;
    }

    private static (int num, int den) ParseTimeBase(string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            int slash = token.IndexOf('/');
            if (slash > 0
                && int.TryParse(token[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
                && int.TryParse(token[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int den)
                && num > 0 && den > 0)
            {
                return (num, den);
            }
        }
        return (1, 1000000);
    }
}

public sealed record CachedVideoProbeInfo(
    HdrInfo? HdrInfo,
    int Width,
    int Height,
    double Fps,
    TimeSpan Duration,
    string CodecName,
    int StreamIndex,
    int TimeBaseNum,
    int TimeBaseDen,
    double StartTimeSec,
    bool ShouldProbeFirstFrameForHdr = false);

public enum HdrTransferFunction
{
    Unknown = 0,
    Pq,     // SMPTE ST 2084 (PQ) - HDR10
    Hlg,    // ARIB STD-B67 (HLG)
}

public enum HdrColorSpace
{
    Unknown = 0,
    Bt2020Nc,   // BT.2020 Non-constant luminance
    Bt2020C,    // BT.2020 Constant luminance
}

public enum HdrColorPrimaries
{
    Bt2020 = 0,
    DisplayP3 = 1,
    Bt709 = 2,
}

public enum HdrColorRange
{
    Limited = 0,
    Full = 1,
}

public struct HdrInfo
{
    public HdrTransferFunction TransferFunction;
    public HdrColorSpace ColorSpace;
    public HdrColorPrimaries ColorPrimaries;
    public HdrColorRange ColorRange;
}
