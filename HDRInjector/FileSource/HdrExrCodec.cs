using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using HDRInjector.Models;

namespace HDRInjector.FileSource;

/// <summary>
/// OpenEXR (.exr) 画像を FFmpeg でネイティブ浮動小数点 (gbrpf16le / gbrpf32le / gbrapf16le / gbrapf32le / grayf16le / grayf32le)
/// のまま読み込み、libswscale による [0,1] クランプを回避して FP16 パイプライン sRGB へ変換するデコーダー。
/// </summary>
public static class HdrExrCodec
{
    public static bool TryDecodeToFp16PipelineSrgb(
        string filePath,
        out int width,
        out int height,
        out Half[] rgba16fPremul)
    {
        width = 0;
        height = 0;
        rgba16fPremul = Array.Empty<Half>();

        if (!File.Exists(filePath) || !HasExrMagic(filePath))
            return false;

        try
        {
            string ffmpeg = FfmpegLocator.FindFfmpeg();
            string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
            if (!File.Exists(ffprobe))
                return false;

            if (!TryProbeStreamInfo(ffprobe, filePath, out width, out height, out string? detectedPixFmt))
                return false;

            long pixelCountLong = (long)width * height;
            if (pixelCountLong <= 0 || pixelCountLong > 64_000_000L)
                return false;

            var (targetPixFmt, planeCount, isHalf, hasAlpha, isGray) = ResolveNativeExrFormat(detectedPixFmt);
            int bytesPerSample = isHalf ? 2 : 4;
            long expectedBytesLong = pixelCountLong * planeCount * bytesPerSample;
            if (expectedBytesLong > int.MaxValue)
                return false;

            int pixelCount = (int)pixelCountLong;
            int expectedBytes = (int)expectedBytesLong;
            byte[] rawBytes = new byte[expectedBytes];

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-hide_banner -v error -i \"{filePath}\" -frames:v 1 -f rawvideo -pix_fmt {targetPixFmt} -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return false;

            var stderrBuilder = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    stderrBuilder.AppendLine(e.Data);
            };
            proc.BeginErrorReadLine();

            int totalRead = 0;
            var stdout = proc.StandardOutput.BaseStream;
            while (totalRead < expectedBytes)
            {
                int read = stdout.Read(rawBytes, totalRead, expectedBytes - totalRead);
                if (read <= 0)
                    break;
                totalRead += read;
            }

            proc.WaitForExit(15000);
            if (!proc.HasExited || proc.ExitCode != 0 || totalRead != expectedBytes)
            {
                Debug.WriteLine($"[HDRInjector][EXR] Decode incomplete ({targetPixFmt}): exit={(proc.HasExited ? proc.ExitCode : -1)}, read={totalRead}/{expectedBytes}, err={stderrBuilder}");
                return false;
            }

            rgba16fPremul = new Half[pixelCount * 4];
            Half[] dst = rgba16fPremul;
            int wLocal = width;
            int hLocal = height;

            Parallel.For(0, hLocal, y =>
            {
                int rowPixel = y * wLocal;
                ReadOnlySpan<byte> rawSpan = rawBytes;
                ReadOnlySpan<Half> halfPlanes = isHalf ? MemoryMarshal.Cast<byte, Half>(rawSpan) : default;
                ReadOnlySpan<float> floatPlanes = !isHalf ? MemoryMarshal.Cast<byte, float>(rawSpan) : default;

                for (int x = 0; x < wLocal; x++)
                {
                    int pi = rowPixel + x;
                    float rLin, gLin, bLin, rawA;

                    if (isGray)
                    {
                        float v = isHalf ? (float)halfPlanes[pi] : floatPlanes[pi];
                        rLin = gLin = bLin = v;
                        rawA = 1.0f;
                    }
                    else
                    {
                        // FFmpeg gbrpf* / gbrapf* planar order is G, B, R (, A)
                        int gIdx = pi;
                        int bIdx = pixelCount + pi;
                        int rIdx = pixelCount * 2 + pi;
                        if (isHalf)
                        {
                            gLin = (float)halfPlanes[gIdx];
                            bLin = (float)halfPlanes[bIdx];
                            rLin = (float)halfPlanes[rIdx];
                            rawA = hasAlpha ? (float)halfPlanes[pixelCount * 3 + pi] : 1.0f;
                        }
                        else
                        {
                            gLin = floatPlanes[gIdx];
                            bLin = floatPlanes[bIdx];
                            rLin = floatPlanes[rIdx];
                            rawA = hasAlpha ? floatPlanes[pixelCount * 3 + pi] : 1.0f;
                        }
                    }

                    rLin = float.IsFinite(rLin) ? rLin : 0.0f;
                    gLin = float.IsFinite(gLin) ? gLin : 0.0f;
                    bLin = float.IsFinite(bLin) ? bLin : 0.0f;
                    float a = hasAlpha ? Math.Clamp(float.IsFinite(rawA) ? rawA : 1.0f, 0.0f, 1.0f) : 1.0f;

                    float sr, sg, sb;
                    if (a > 1e-6f)
                    {
                        // OpenEXR uses premultiplied (associated) linear RGB; un-premultiply for extended-sRGB encoding.
                        float invA = 1.0f / a;
                        sr = HdrColorMath.ExtendedSrgbEncode(rLin * invA) * a;
                        sg = HdrColorMath.ExtendedSrgbEncode(gLin * invA) * a;
                        sb = HdrColorMath.ExtendedSrgbEncode(bLin * invA) * a;
                    }
                    else
                    {
                        sr = HdrColorMath.ExtendedSrgbEncode(rLin);
                        sg = HdrColorMath.ExtendedSrgbEncode(gLin);
                        sb = HdrColorMath.ExtendedSrgbEncode(bLin);
                    }

                    int di = pi * 4;
                    dst[di + 0] = (Half)sr;
                    dst[di + 1] = (Half)sg;
                    dst[di + 2] = (Half)sb;
                    dst[di + 3] = (Half)a;
                }
            });

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][EXR] Decode failed for '{filePath}': {ex.Message}");
            width = 0;
            height = 0;
            rgba16fPremul = Array.Empty<Half>();
            return false;
        }
    }

    private static (string pixFmt, int planes, bool isHalf, bool hasAlpha, bool isGray) ResolveNativeExrFormat(string? detectedPixFmt)
    {
        return detectedPixFmt?.Trim().ToLowerInvariant() switch
        {
            "gbrpf16le" => ("gbrpf16le", 3, true, false, false),
            "gbrpf32le" => ("gbrpf32le", 3, false, false, false),
            "gbrapf16le" => ("gbrapf16le", 4, true, true, false),
            "gbrapf32le" => ("gbrapf32le", 4, false, true, false),
            "grayf16le" => ("grayf16le", 1, true, false, true),
            "grayf32le" => ("grayf32le", 1, false, false, true),
            _ => ("gbrapf32le", 4, false, true, false),
        };
    }

    private static bool HasExrMagic(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> magic = stackalloc byte[4];
            return fs.Read(magic) == 4 && magic[0] == 0x76 && magic[1] == 0x2F && magic[2] == 0x31 && magic[3] == 0x01;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryProbeStreamInfo(
        string ffprobe,
        string filePath,
        out int width,
        out int height,
        out string? pixFmt)
    {
        width = 0;
        height = 0;
        pixFmt = null;

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            Arguments = $"-v error -select_streams v:0 -show_entries stream=width,height,pix_fmt -of default=noprint_wrappers=1 \"{filePath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi);
        if (proc == null)
            return false;

        string stdout = proc.StandardOutput.ReadToEnd();
        proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        if (!proc.HasExited || proc.ExitCode != 0)
            return false;

        foreach (string line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("width=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w))
            {
                width = w;
            }
            else if (line.StartsWith("height=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
            {
                height = h;
            }
            else if (line.StartsWith("pix_fmt=", StringComparison.OrdinalIgnoreCase))
            {
                pixFmt = line.Substring(8).Trim();
            }
        }
        return width > 0 && height > 0;
    }
}
