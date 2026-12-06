using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video.Effects;
using HDRInjector.Settings;

namespace HDRInjector.Patches;

/// <summary>
/// Direct2D エフェクトグラフ全体のバッファ精度を 16bit Float に昇格し、
/// DrawingEffect (opacityEffect) の ClampOutput を false に設定するパッチ。
/// SDR 動画 (8bit UNorm ビットマップ入力) に HDR エフェクトを重ねた際、
/// Direct2D が下流ノードを 8bit UNorm へダウングレードして 1.0 でクランプする問題を防ぐ。
/// </summary>
internal static class DrawingEffectClampPatch
{
    private static readonly ConditionalWeakTable<object, object> PromotedVideoSources = new();
    private static readonly object PromotedSentinel = new();

    private static readonly Type? VideoSourceType =
        AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.Items.VideoSource, YukkuriMovieMaker");
    private static readonly FieldInfo? VideoSourceInnerField =
        VideoSourceType?.GetField("source", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly Type? CachedVideoFileSourceType =
        AccessTools.TypeByName("YukkuriMovieMaker.Plugin.CachedVideoFileSource, YukkuriMovieMaker.Plugin");
    private static readonly FieldInfo? CachedResourceField =
        CachedVideoFileSourceType?.GetField("resource", BindingFlags.Instance | BindingFlags.NonPublic);

    public static void Apply(Harmony harmony)
    {
        try
        {
            var createEffectMethod = typeof(DrawingEffect).GetMethod(
                "CreateEffect",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(IGraphicsDevicesAndContext) },
                null
            );

            if (createEffectMethod != null)
            {
                var postfix = typeof(DrawingEffectClampPatch).GetMethod(
                    nameof(Postfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(createEffectMethod, postfix: new HarmonyMethod(postfix));
                System.Diagnostics.Debug.WriteLine("[HDRInjector][DrawClamp] Patch installed on DrawingEffect.CreateEffect.");
            }
            else
            {
                System.Diagnostics.Debug.WriteLine("[HDRInjector][DrawClamp] DrawingEffect.CreateEffect not found.");
            }

            var vsUpdate = VideoSourceType?.GetMethod(
                "Update",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (vsUpdate != null)
            {
                var vsPostfix = typeof(DrawingEffectClampPatch).GetMethod(
                    nameof(VideoSourceUpdatePostfix), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(vsUpdate, postfix: new HarmonyMethod(vsPostfix));
                System.Diagnostics.Debug.WriteLine("[HDRInjector][DrawClamp] Patch installed on VideoSource.Update (FP16 precision promotion).");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[HDRInjector][DrawClamp] Apply error: {ex}");
        }
    }

    internal static unsafe void SetPrecision16Float(ID2D1Effect? effect)
    {
        if (effect == null) return;
        try
        {
            int precision = (int)BufferPrecision.PerChannel16Float;
            effect.SetValue((int)Property.Precision, PropertyType.Enum, &precision, sizeof(int));
        }
        catch
        {
        }
    }

    internal static unsafe void SetColorMatrixClampOutputFalse(ID2D1Effect? effect)
    {
        if (effect == null) return;
        try
        {
            // D2D1_COLORMATRIX_PROP_CLAMP_OUTPUT = 2
            int falseVal = 0;
            effect.SetValue(2, PropertyType.Bool, &falseVal, sizeof(int));
        }
        catch
        {
        }
    }

    private static void Postfix(DrawingEffect __instance)
    {
        if (!HdrInjectorSettings.Default.EnableHdr) return;
        try
        {
            var type = __instance.GetType();
            PromoteFieldEffect(type, __instance, "zoomEffect");
            PromoteFieldEffect(type, __instance, "cropEffect");
            PromoteFieldEffect(type, __instance, "renderEffect");
            var opacity = PromoteFieldEffect(type, __instance, "opacityEffect");
            SetColorMatrixClampOutputFalse(opacity);
        }
        catch
        {
        }
    }

    private static void VideoSourceUpdatePostfix(object __instance)
    {
        if (!HdrInjectorSettings.Default.EnableHdr || VideoSourceInnerField == null)
            return;

        try
        {
            object? source = VideoSourceInnerField.GetValue(__instance);
            if (source == null)
                return;

            object inner = UnwrapCachedVideoSource(source);
            if (PromotedVideoSources.TryGetValue(inner, out _))
                return;

            PromotedVideoSources.TryAdd(inner, PromotedSentinel);

            var t = inner.GetType();
            PromoteFieldEffect(t, inner, "centeringEffect");
            PromoteFieldEffect(t, inner, "premultiplyEffect");
            PromoteFieldEffect(t, inner, "cropEffect");

            var sampleSourceField = t.GetField("sampleSource", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (sampleSourceField?.GetValue(inner) is object sampleSource)
            {
                PromoteFieldEffect(sampleSource.GetType(), sampleSource, "effect");
            }
        }
        catch
        {
        }
    }

    private static object UnwrapCachedVideoSource(object source)
    {
        try
        {
            if (CachedResourceField != null && CachedVideoFileSourceType != null && CachedVideoFileSourceType.IsInstanceOfType(source))
            {
                object? res = CachedResourceField.GetValue(source);
                if (res != null)
                {
                    var innerProp = res.GetType().GetProperty("Source", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (innerProp?.GetValue(res) is object unwrapped)
                        return unwrapped;
                }
            }
        }
        catch
        {
        }
        return source;
    }

    private static ID2D1Effect? PromoteFieldEffect(Type type, object instance, string fieldName)
    {
        try
        {
            var field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field?.GetValue(instance) is ID2D1Effect effect)
            {
                SetPrecision16Float(effect);
                return effect;
            }
        }
        catch
        {
        }
        return null;
    }
}
