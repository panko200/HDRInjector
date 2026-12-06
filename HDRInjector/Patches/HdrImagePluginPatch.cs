using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using HDRInjector.FileSource;
using HDRInjector.Settings;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;
using YukkuriMovieMaker.Settings;

namespace HDRInjector.Patches;

/// <summary>
/// 1. PluginLoader.ImageFileSourcePlugins の先頭に HdrPngImageFileSourcePlugin を配置する。
/// 2. BitmapBrushSource.Update 内で FP16 HDR 画像/動画からビットマップ複製する際、
///    B8G8R8A8_UNorm のまま CopyFromBitmap / DrawImage してクランプや失敗が起きるのを防ぐため
///    CreateEmptyBitmap の Format を R16G16B16A16_Float に差し替える。
/// </summary>
internal static class HdrImagePluginPatch
{
    private static readonly object CacheLock = new();
    private static IEnumerable<IImageFileSourcePlugin>? lastSource;
    private static IImageFileSourcePlugin[]? cachedOrdered;

    private static readonly FieldInfo? OrderedImageField =
        typeof(PluginLoader).GetField("orderedImageSourcePlugins", BindingFlags.Static | BindingFlags.NonPublic);

    private static readonly AsyncLocal<object?> CurrentBrushSource = new();
    private static readonly Type? BitmapBrushSourceType =
        AccessTools.TypeByName("YukkuriMovieMaker.Brush.BitmapBrushSource, YukkuriMovieMaker");
    private static readonly FieldInfo? ImageFileSourceField =
        BitmapBrushSourceType?.GetField("imageFileSource", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? VideoFileSourceField =
        BitmapBrushSourceType?.GetField("videoFileSource", BindingFlags.Instance | BindingFlags.NonPublic);

    public static void Apply(Harmony harmony)
    {
        try
        {
            var prop = typeof(PluginLoader).GetProperty(
                nameof(PluginLoader.ImageFileSourcePlugins),
                BindingFlags.Static | BindingFlags.Public);
            var getter = prop?.GetGetMethod();
            if (getter != null)
            {
                var postfix = typeof(HdrImagePluginPatch).GetMethod(
                    nameof(OrderPostfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(getter, postfix: new HarmonyMethod(postfix));
                Debug.WriteLine("[HDRInjector][HdrPng] Patch installed on PluginLoader.ImageFileSourcePlugins.");
            }

            var updateOrder = typeof(PluginLoader).GetMethod(
                "UpdatePluginOrder",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (updateOrder != null)
            {
                var orderPostfix = typeof(HdrImagePluginPatch).GetMethod(
                    nameof(UpdateOrderPostfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(updateOrder, postfix: new HarmonyMethod(orderPostfix));
            }

            ReorderStaticField();

            if (BitmapBrushSourceType != null)
            {
                var updateMethod = BitmapBrushSourceType.GetMethod(
                    "Update",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (updateMethod != null)
                {
                    var pre = typeof(HdrImagePluginPatch).GetMethod(nameof(BrushUpdatePrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    var fin = typeof(HdrImagePluginPatch).GetMethod(nameof(BrushUpdateFinalizer), BindingFlags.Static | BindingFlags.NonPublic);
                    harmony.Patch(updateMethod, prefix: new HarmonyMethod(pre), finalizer: new HarmonyMethod(fin));
                }

                var exType = typeof(ID2D1DeviceContextEx);
                var createEmpty = exType.GetMethod(
                    nameof(ID2D1DeviceContextEx.CreateEmptyBitmap),
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { typeof(ID2D1DeviceContext), typeof(int), typeof(int), typeof(BitmapOptions), typeof(Format), typeof(int) },
                    null);
                if (createEmpty != null)
                {
                    var cePre = typeof(HdrImagePluginPatch).GetMethod(nameof(CreateEmptyBitmapPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    harmony.Patch(createEmpty, prefix: new HarmonyMethod(cePre));
                    Debug.WriteLine("[HDRInjector][HdrPng] Patched BitmapBrushSource + ID2D1DeviceContextEx.CreateEmptyBitmap.");
                }
            }

            RegisterExrImageExtension(harmony);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPng] Apply error: {ex}");
        }
    }

    private static void RegisterExrImageExtension(Harmony harmony)
    {
        try
        {
            var getFileType = typeof(FileExtensions).GetMethod(
                nameof(FileExtensions.GetFileType),
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { typeof(string) },
                null);
            if (getFileType != null)
            {
                var postfix = typeof(HdrImagePluginPatch).GetMethod(nameof(GetFileTypePostfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(getFileType, postfix: new HarmonyMethod(postfix));
            }

            var extensions = SettingsBase<FileSettings>.Default?.FileExtensions;
            if (extensions != null && !extensions.Any(x => string.Equals(x.Extention, "exr", StringComparison.OrdinalIgnoreCase)))
            {
                extensions.Add(new FileExtension { FileType = FileType.画像, Extention = "exr" });
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][EXR] FileType registration skipped: {ex.Message}");
        }
    }

    private static void GetFileTypePostfix(string? filePath, ref FileType __result)
    {
        if (!HdrInjectorSettings.Default.EnableHdr || string.IsNullOrEmpty(filePath))
            return;
        if (filePath.EndsWith(".exr", StringComparison.OrdinalIgnoreCase))
            __result |= FileType.画像;
    }

    private static void UpdateOrderPostfix()
    {
        ReorderStaticField();
    }

    private static void ReorderStaticField()
    {
        if (!HdrInjectorSettings.Default.EnableHdr || OrderedImageField == null)
            return;

        if (OrderedImageField.GetValue(null) is IImageFileSourcePlugin[] current
            && HdrVideoPluginPatch.TryMovePreferredFirst(current, static p => p is HdrPngImageFileSourcePlugin, out var reordered))
        {
            OrderedImageField.SetValue(null, reordered);
        }
    }

    private static void OrderPostfix(ref IEnumerable<IImageFileSourcePlugin> __result)
    {
        if (!HdrInjectorSettings.Default.EnableHdr || __result == null)
            return;

        lock (CacheLock)
        {
            if (ReferenceEquals(__result, lastSource) && cachedOrdered != null)
            {
                __result = cachedOrdered;
                return;
            }

            var array = __result as IImageFileSourcePlugin[] ?? __result.ToArray();
            if (!HdrVideoPluginPatch.TryMovePreferredFirst(array, static p => p is HdrPngImageFileSourcePlugin, out var reordered))
            {
                lastSource = __result;
                cachedOrdered = array;
                return;
            }

            lastSource = __result;
            cachedOrdered = reordered;
            __result = reordered;
        }
    }

    private static void BrushUpdatePrefix(object __instance)
    {
        if (HdrInjectorSettings.Default.EnableHdr)
            CurrentBrushSource.Value = __instance;
    }

    private static Exception? BrushUpdateFinalizer(Exception? __exception)
    {
        CurrentBrushSource.Value = null;
        return __exception;
    }

    private static bool CreateEmptyBitmapPrefix(ref Format format, ref int pixelBytes)
    {
        if (CurrentBrushSource.Value is not object brush)
            return true;

        try
        {
            bool needsFp16 = (ImageFileSourceField?.GetValue(brush) is IImageFileSource img
                              && img.Output.PixelFormat.Format == Format.R16G16B16A16_Float)
                          || VideoFileSourceField?.GetValue(brush) != null;

            if (needsFp16)
            {
                format = Format.R16G16B16A16_Float;
                pixelBytes = 8;
            }
        }
        catch { }

        return true;
    }
}
