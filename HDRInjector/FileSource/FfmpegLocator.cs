using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace HDRInjector.FileSource;

/// <summary>
/// Resolves YMM4's bundled FFmpeg / FFprobe binaries consistently across input and export paths.
/// </summary>
internal static class FfmpegLocator
{
    public static string FindFfmpeg()
    {
        if (TryGetFromYmm4Locator(out string ffmpegPath))
            return ffmpegPath;

        string appDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(appDir, "Resources", "bin", "x64", "ffmpeg", "ffmpeg.exe"),
            Path.Combine(appDir, "ffmpeg.exe"),
            Path.Combine(appDir, "ffmpeg", "ffmpeg.exe"),
            Path.Combine(appDir, "tools", "ffmpeg.exe"),
        };

        foreach (string path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        return "ffmpeg";
    }

    public static string? FindFfprobe()
    {
        if (TryGetFromYmm4Locator(out string ffmpegPath))
        {
            string? dir = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrEmpty(dir))
            {
                string ffprobe = Path.Combine(dir, "ffprobe.exe");
                if (File.Exists(ffprobe))
                    return ffprobe;
            }
        }

        string appDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(appDir, "Resources", "bin", "x64", "ffmpeg", "ffprobe.exe"),
            Path.Combine(appDir, "ffprobe.exe"),
            Path.Combine(appDir, "ffmpeg", "ffprobe.exe"),
            Path.Combine(appDir, "tools", "ffprobe.exe"),
        };

        foreach (string path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "ffprobe",
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process != null)
            {
                process.WaitForExit(2000);
                if (process.ExitCode == 0)
                    return "ffprobe";
            }
        }
        catch { }

        return null;
    }

    public static string FindFfmpegDirectory()
    {
        if (TryGetDllDirectoryFromYmm4Locator(out string dllDir) && HasFfmpegNativeDlls(dllDir))
            return dllDir;

        if (TryGetFromYmm4Locator(out string ffmpegPath))
        {
            string? dir = Path.GetDirectoryName(ffmpegPath);
            if (!string.IsNullOrEmpty(dir) && HasFfmpegNativeDlls(dir))
                return dir;
        }

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "Resources", "bin", "x64", "ffmpeg"),
            baseDir,
            Path.Combine(baseDir, "ffmpeg"),
            Path.Combine(baseDir, "Resources", "ffmpeg"),
        };

        foreach (string path in candidates)
        {
            if (HasFfmpegNativeDlls(path))
                return path;
        }

        foreach (string path in candidates)
        {
            if (Directory.Exists(path))
                return path;
        }

        return candidates[0];
    }

    private static bool HasFfmpegNativeDlls(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return false;

        try
        {
            bool hasAvCodec = Directory.EnumerateFiles(dir, "avcodec*.dll").Any();
            bool hasAvFormat = Directory.EnumerateFiles(dir, "avformat*.dll").Any();
            bool hasAvUtil = Directory.EnumerateFiles(dir, "avutil*.dll").Any();
            return hasAvCodec && hasAvFormat && hasAvUtil;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetDllDirectoryFromYmm4Locator(out string dllDirectory)
    {
        dllDirectory = string.Empty;
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(
                    a.GetName().Name,
                    "YukkuriMovieMaker.Plugin.FileSource.FFmpeg",
                    StringComparison.OrdinalIgnoreCase));

            assembly ??= Assembly.Load("YukkuriMovieMaker.Plugin.FileSource.FFmpeg");

            var locator = assembly.GetType(
                "YukkuriMovieMaker.Plugin.FileSource.FFmpeg.FFmpegResourceLocator",
                throwOnError: false);
            var method = locator?.GetMethod(
                "GetFFmpegDllDirectory",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            if (method != null && method.GetParameters().Length == 0
                && method.Invoke(null, null) is string path
                && Directory.Exists(path))
            {
                dllDirectory = path;
                return true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][FFmpeg] FFmpegResourceLocator DLL dir lookup failed: {ex.Message}");
        }

        return false;
    }

    private static bool TryGetFromYmm4Locator(out string ffmpegPath)
    {
        ffmpegPath = string.Empty;
        try
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(
                    a.GetName().Name,
                    "YukkuriMovieMaker.Plugin.FileSource.FFmpeg",
                    StringComparison.OrdinalIgnoreCase));

            assembly ??= Assembly.Load("YukkuriMovieMaker.Plugin.FileSource.FFmpeg");

            var locator = assembly.GetType(
                "YukkuriMovieMaker.Plugin.FileSource.FFmpeg.FFmpegResourceLocator",
                throwOnError: false);
            var method = locator?.GetMethod(
                "GetFFmpegExePath",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            if (method != null && method.GetParameters().Length == 0
                && method.Invoke(null, null) is string path
                && File.Exists(path))
            {
                ffmpegPath = path;
                return true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][FFmpeg] FFmpegResourceLocator lookup failed: {ex.Message}");
        }

        return false;
    }
}
