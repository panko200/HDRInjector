using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HDRInjector.FileSource;
using HDRInjector.Settings;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace HDRInjector.Patches;

/// <summary>
/// PluginLoader.VideoFileSourcePlugins の列挙順で HdrVideoFileSourcePlugin を最優先にするパッチ。
/// YMM4 標準の VideoFileSourceFactory / CachedVideoFileSource / CacheProvider のキャッシュ機構をそのまま活かしつつ、
/// HDR 動画に対して SDR デコーダを重複生成しないようにする。
/// </summary>
internal static class HdrVideoPluginPatch
{
    private static readonly object CacheLock = new();
    private static IEnumerable<IVideoFileSourcePlugin>? lastSource;
    private static IVideoFileSourcePlugin[]? cachedOrdered;

    private static readonly FieldInfo? OrderedVideoField =
        typeof(PluginLoader).GetField("orderedVideoSourcePlugins", BindingFlags.Static | BindingFlags.NonPublic);

    public static void Apply(Harmony harmony)
    {
        try
        {
            var prop = typeof(PluginLoader).GetProperty(
                nameof(PluginLoader.VideoFileSourcePlugins),
                BindingFlags.Static | BindingFlags.Public);
            var getter = prop?.GetGetMethod();

            if (getter != null)
            {
                var postfix = typeof(HdrVideoPluginPatch).GetMethod(
                    nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(getter, postfix: new HarmonyMethod(postfix));
            }

            var updateOrder = typeof(PluginLoader).GetMethod(
                "UpdatePluginOrder",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (updateOrder != null)
            {
                var orderPostfix = typeof(HdrVideoPluginPatch).GetMethod(
                    nameof(UpdateOrderPostfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(updateOrder, postfix: new HarmonyMethod(orderPostfix));
            }

            ReorderStaticField();
            Debug.WriteLine("[HDRInjector][HdrPlugin] Patch installed on PluginLoader.VideoFileSourcePlugins & UpdatePluginOrder.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPlugin] Apply error: {ex}");
        }
    }

    private static void UpdateOrderPostfix()
    {
        ReorderStaticField();
    }

    private static void ReorderStaticField()
    {
        if (!HdrInjectorSettings.Default.EnableHdr || OrderedVideoField == null)
            return;

        if (OrderedVideoField.GetValue(null) is IVideoFileSourcePlugin[] current
            && TryMovePreferredFirst(current, static p => p is HdrVideoFileSourcePlugin, out var reordered))
        {
            OrderedVideoField.SetValue(null, reordered);
        }
    }

    internal static bool TryMovePreferredFirst<T>(T[] array, Func<T, bool> isPreferred, out T[] reordered)
    {
        reordered = array;
        if (array.Length <= 1 || isPreferred(array[0]))
            return false;

        int preferredIndex = Array.FindIndex(array, p => isPreferred(p));
        if (preferredIndex <= 0)
            return false;

        var copy = new T[array.Length];
        copy[0] = array[preferredIndex];
        Array.Copy(array, 0, copy, 1, preferredIndex);
        if (preferredIndex + 1 < array.Length)
            Array.Copy(array, preferredIndex + 1, copy, preferredIndex + 1, array.Length - preferredIndex - 1);

        reordered = copy;
        return true;
    }

    private static void Postfix(ref IEnumerable<IVideoFileSourcePlugin> __result)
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

            var array = __result as IVideoFileSourcePlugin[] ?? __result.ToArray();
            if (!TryMovePreferredFirst(array, static p => p is HdrVideoFileSourcePlugin, out var reordered))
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
}
