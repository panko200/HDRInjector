using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;
using HarmonyLib;
using HDRInjector.FileSource;

namespace HDRInjector.Patches;

/// <summary>
/// Fixes multi-second (SSD) / multi-minute (HDD) playback-start freezes when seeking far into
/// Matroska/WebM files in YMM4's FFmpegAudioFileSource.
///
/// OBS / mkvmerge / YouTube MKV &amp; WebM files index only video keyframes in Matroska Cues.
/// Calling avformat_seek_file(fmt, audioStreamIndex, ...) forces libavformat's matroska_read_seek
/// to fall back to a sequential linear scan from byte 0 across the entire file on the UI thread.
/// Seeking via default stream (-1) in AV_TIME_BASE microseconds uses the video Cues index in &lt;1 ms
/// and lands immediately before the target timestamp.
/// </summary>
internal static class FFmpegAudioSeekPatch
{
    private const int AvMediaTypeVideo = 0;
    private const int AvDispositionAttachedPic = 0x0400;

    private static readonly int OffsetFormatCtxIformat = (int)Marshal.OffsetOf<AVFormatContext>("iformat");
    private static readonly int OffsetFormatCtxNbStreams = (int)Marshal.OffsetOf<AVFormatContext>("nb_streams");
    private static readonly int OffsetFormatCtxStreams = (int)Marshal.OffsetOf<AVFormatContext>("streams");
    private static readonly int OffsetInputFormatName = (int)Marshal.OffsetOf<AVInputFormat>("name");
    private static readonly int OffsetStreamTimeBase = (int)Marshal.OffsetOf<AVStream>("time_base");
    private static readonly int OffsetStreamCodecPar = (int)Marshal.OffsetOf<AVStream>("codecpar");
    private static readonly int OffsetStreamDisposition = (int)Marshal.OffsetOf<AVStream>("disposition");
    private static readonly int OffsetCodecParType = (int)Marshal.OffsetOf<AVCodecParameters>("codec_type");

    private static Harmony? harmonyInstance;
    private static int patched;
    private static readonly object NativeLock = new();
    private static AvFormatSeekFileDelegate? cachedSeekFile;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AvFormatSeekFileDelegate(IntPtr s, int streamIndex, long minTs, long ts, long maxTs, int flags);

    public static bool IsPatched => Volatile.Read(ref patched) == 1;

    public static void Apply(Harmony harmony)
    {
        harmonyInstance = harmony;
        if (TryPatchLoadedAssembly())
            return;

        AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        if (IsPatched)
            return;

        string? name = args.LoadedAssembly.GetName().Name;
        if (string.Equals(name, "YukkuriMovieMaker.Plugin.FileSource.FFmpeg", StringComparison.OrdinalIgnoreCase))
        {
            TryPatchLoadedAssembly(args.LoadedAssembly);
        }
    }

    private static bool TryPatchLoadedAssembly(Assembly? specificAssembly = null)
    {
        if (IsPatched)
            return true;

        try
        {
            Type? targetType = specificAssembly?.GetType("YukkuriMovieMaker.Plugin.FileSource.FFmpeg.FFmpegAudioFileSource", throwOnError: false);

            if (targetType == null)
            {
                targetType = Type.GetType(
                    "YukkuriMovieMaker.Plugin.FileSource.FFmpeg.FFmpegAudioFileSource, YukkuriMovieMaker.Plugin.FileSource.FFmpeg",
                    throwOnError: false);
            }

            if (targetType == null)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(asm.GetName().Name, "YukkuriMovieMaker.Plugin.FileSource.FFmpeg", StringComparison.OrdinalIgnoreCase))
                        continue;

                    targetType = asm.GetType("YukkuriMovieMaker.Plugin.FileSource.FFmpeg.FFmpegAudioFileSource", throwOnError: false);
                    if (targetType != null)
                        break;
                }
            }

            if (targetType == null)
                return false;

            var seekMethod = targetType.GetMethod("Seek", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(TimeSpan) }, null);
            if (seekMethod == null || harmonyInstance == null)
                return false;

            if (Interlocked.CompareExchange(ref patched, 1, 0) != 0)
                return true;

            var transpiler = typeof(FFmpegAudioSeekPatch).GetMethod(nameof(SeekTranspiler), BindingFlags.Static | BindingFlags.NonPublic);
            harmonyInstance.Patch(seekMethod, transpiler: new HarmonyMethod(transpiler));
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            Debug.WriteLine("[HDRInjector][AudioSeek] Transpiler installed on FFmpegAudioFileSource.Seek(TimeSpan).");
            return true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref patched, 0);
            Debug.WriteLine($"[HDRInjector][AudioSeek] Patch failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static IEnumerable<CodeInstruction> SeekTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var replacement = typeof(FFmpegAudioSeekPatch).GetMethod(nameof(FastSeekFile), BindingFlags.Static | BindingFlags.Public)
            ?? throw new MissingMethodException(nameof(FFmpegAudioSeekPatch), nameof(FastSeekFile));

        bool replaced = false;
        foreach (var instr in instructions)
        {
            if ((instr.opcode == OpCodes.Call || instr.opcode == OpCodes.Callvirt)
                && instr.operand is MethodInfo mi
                && string.Equals(mi.Name, "avformat_seek_file", StringComparison.Ordinal)
                && mi.GetParameters().Length == 6)
            {
                yield return new CodeInstruction(OpCodes.Call, replacement)
                {
                    labels = instr.labels,
                    blocks = instr.blocks
                };
                replaced = true;
                continue;
            }

            yield return instr;
        }

        if (!replaced)
        {
            Debug.WriteLine("[HDRInjector][AudioSeek] WARNING: avformat_seek_file call not found in FFmpegAudioFileSource.Seek.");
        }
    }

    /// <summary>
    /// Drop-in replacement for FFmpeg.AutoGen.ffmpeg.avformat_seek_file inside FFmpegAudioFileSource.Seek.
    /// Uses void* instead of AVFormatContext* to avoid FFmpeg.AutoGen assembly version skew between build and runtime.
    /// </summary>
    public static unsafe int FastSeekFile(void* fmtPtr, int streamIndex, long minTs, long ts, long maxTs, int flags)
    {
        var seekFile = GetNativeSeekFile();
        if (seekFile == null)
            return -1;

        if (fmtPtr != null && streamIndex >= 0)
        {
            try
            {
                IntPtr fmt = (IntPtr)fmtPtr;
                if (IsMatroskaOrWebmWithVideoStream(fmt, streamIndex, out int tbNum, out int tbDen))
                {
                    long minTsUs = RescaleToMicroseconds(minTs, tbNum, tbDen);
                    long tsUs = RescaleToMicroseconds(ts, tbNum, tbDen);
                    long maxTsUs = (maxTs == ts)
                        ? tsUs
                        : RescaleToMicroseconds(maxTs, tbNum, tbDen);

                    int rc = seekFile(fmt, -1, minTsUs, tsUs, maxTsUs, flags);
                    if (rc >= 0)
                        return rc;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HDRInjector][AudioSeek] FastSeekFile fallback: {ex.Message}");
            }
        }

        return seekFile((IntPtr)fmtPtr, streamIndex, minTs, ts, maxTs, flags);
    }

    private static bool IsMatroskaOrWebmWithVideoStream(IntPtr fmt, int audioStreamIndex, out int audioTbNum, out int audioTbDen)
    {
        audioTbNum = 0;
        audioTbDen = 0;

        IntPtr iformatPtr = Marshal.ReadIntPtr(fmt, OffsetFormatCtxIformat);
        if (iformatPtr == IntPtr.Zero)
            return false;

        IntPtr namePtr = Marshal.ReadIntPtr(iformatPtr, OffsetInputFormatName);
        if (namePtr == IntPtr.Zero)
            return false;

        string? formatName = Marshal.PtrToStringUTF8(namePtr);
        if (string.IsNullOrEmpty(formatName))
            return false;

        if (!formatName.Contains("matroska", StringComparison.OrdinalIgnoreCase)
            && !formatName.Contains("webm", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int nbStreams = Marshal.ReadInt32(fmt, OffsetFormatCtxNbStreams);
        IntPtr streamsPtr = Marshal.ReadIntPtr(fmt, OffsetFormatCtxStreams);
        if (streamsPtr == IntPtr.Zero || audioStreamIndex >= nbStreams)
            return false;

        bool hasNormalVideoStream = false;
        for (int i = 0; i < nbStreams; i++)
        {
            IntPtr st = Marshal.ReadIntPtr(streamsPtr, i * IntPtr.Size);
            if (st == IntPtr.Zero)
                continue;

            IntPtr cp = Marshal.ReadIntPtr(st, OffsetStreamCodecPar);
            if (cp == IntPtr.Zero)
                continue;

            int codecType = Marshal.ReadInt32(cp, OffsetCodecParType);
            int disposition = Marshal.ReadInt32(st, OffsetStreamDisposition);
            if (codecType == AvMediaTypeVideo && (disposition & AvDispositionAttachedPic) == 0)
            {
                hasNormalVideoStream = true;
                break;
            }
        }

        if (!hasNormalVideoStream)
            return false;

        IntPtr audioStreamPtr = Marshal.ReadIntPtr(streamsPtr, audioStreamIndex * IntPtr.Size);
        if (audioStreamPtr == IntPtr.Zero)
            return false;

        audioTbNum = Marshal.ReadInt32(audioStreamPtr, OffsetStreamTimeBase);
        audioTbDen = Marshal.ReadInt32(audioStreamPtr, OffsetStreamTimeBase + 4);
        return audioTbNum > 0 && audioTbDen > 0;
    }

    private static long RescaleToMicroseconds(long value, int tbNum, int tbDen)
    {
        if (value == long.MinValue)
            return long.MinValue;
        if (value == long.MaxValue)
            return long.MaxValue;

        Int128 scaled = ((Int128)value * tbNum * 1_000_000) / tbDen;
        if (scaled <= long.MinValue)
            return long.MinValue;
        if (scaled >= long.MaxValue)
            return long.MaxValue;
        return (long)scaled;
    }

    private static AvFormatSeekFileDelegate? GetNativeSeekFile()
    {
        var existing = cachedSeekFile;
        if (existing != null)
            return existing;

        lock (NativeLock)
        {
            if (cachedSeekFile != null)
                return cachedSeekFile;

            IntPtr avFormatHandle = IntPtr.Zero;

            try
            {
                using var proc = Process.GetCurrentProcess();
                foreach (ProcessModule mod in proc.Modules)
                {
                    if (mod.ModuleName != null && mod.ModuleName.StartsWith("avformat", StringComparison.OrdinalIgnoreCase))
                    {
                        avFormatHandle = mod.BaseAddress;
                        break;
                    }
                }
            }
            catch
            {
                // ProcessModule enumeration may fail transiently; fallback to loading from FFmpeg directory.
            }

            if (avFormatHandle == IntPtr.Zero)
            {
                string root = FfmpegLocator.FindFfmpegDirectory();
                if (Directory.Exists(root))
                {
                    string? avFormatDll = Directory.GetFiles(root, "avformat-*.dll").FirstOrDefault()
                        ?? (File.Exists(Path.Combine(root, "avformat.dll")) ? Path.Combine(root, "avformat.dll") : null);
                    if (!string.IsNullOrEmpty(avFormatDll))
                    {
                        NativeLibrary.TryLoad(avFormatDll, out avFormatHandle);
                    }
                }
            }

            if (avFormatHandle != IntPtr.Zero
                && NativeLibrary.TryGetExport(avFormatHandle, "avformat_seek_file", out IntPtr exportPtr)
                && exportPtr != IntPtr.Zero)
            {
                cachedSeekFile = Marshal.GetDelegateForFunctionPointer<AvFormatSeekFileDelegate>(exportPtr);
            }

            return cachedSeekFile;
        }
    }
}
