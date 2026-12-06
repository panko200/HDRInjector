using System;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using HDRInjector.FileWriter;
using HDRInjector.Settings;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;

namespace HDRInjector.Patches;

/// <summary>
/// YMM4 標準のサムネイル保存 (SaveImage) やクリップボードコピー (SaveImageToClipboard) が呼ぶ
/// TimelineVideoPlayer.RenderCurrentFrameBitmap を横取りし、
/// FP16 レンダリング + HDR→SDR トーンマップ済みの R8G8B8A8_UNorm ビットマップを返す。
/// </summary>
internal static class SdrImageSavePatch
{
    private static readonly Type? PlayerType =
        AccessTools.TypeByName("YukkuriMovieMaker.Player.TimelineVideoPlayer, YukkuriMovieMaker");
    private static readonly Type? TimelineSourceType =
        AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.TimelineSource, YukkuriMovieMaker");

    private static readonly FieldInfo? TimelineField =
        PlayerType != null ? AccessTools.Field(PlayerType, "timeline") : null;
    private static readonly FieldInfo? ScenesField =
        PlayerType != null ? AccessTools.Field(PlayerType, "scenes") : null;
    private static readonly PropertyInfo? PositionProp =
        PlayerType?.GetProperty("Position", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? TimelineSourceOutputProp =
        TimelineSourceType?.GetProperty("Output", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? TimelineSourceUpdateMethod =
        TimelineSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public);

    public static void Apply(Harmony harmony)
    {
        try
        {
            if (PlayerType == null)
            {
                Debug.WriteLine("[HDRInjector][SdrImgPatch] TimelineVideoPlayer type not found.");
                return;
            }

            var renderMethod = PlayerType.GetMethod(
                "RenderCurrentFrameBitmap",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(IGraphicsDevicesAndContext), typeof(bool) },
                null);

            if (renderMethod == null)
            {
                Debug.WriteLine("[HDRInjector][SdrImgPatch] RenderCurrentFrameBitmap not found.");
                return;
            }

            var prefix = typeof(SdrImageSavePatch).GetMethod(
                nameof(RenderCurrentFrameBitmapPrefix),
                BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(renderMethod, prefix: new HarmonyMethod(prefix));
            Debug.WriteLine("[HDRInjector][SdrImgPatch] Patch installed on TimelineVideoPlayer.RenderCurrentFrameBitmap.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][SdrImgPatch] Apply error: {ex}");
        }
    }

    private static bool RenderCurrentFrameBitmapPrefix(
        object __instance,
        IGraphicsDevicesAndContext devicesAndContext,
        bool alpha,
        ref ID2D1Bitmap1 __result)
    {
        var settings = HdrInjectorSettings.Default;
        if (!settings.EnableHdr || !settings.ToneMapStandardImageSave)
            return true;

        if (TimelineField == null || ScenesField == null || TimelineSourceType == null
            || TimelineSourceUpdateMethod == null || TimelineSourceOutputProp == null)
        {
            return true;
        }

        try
        {
            if (TimelineField.GetValue(__instance) is not Timeline timeline
                || ScenesField.GetValue(__instance) is not Scenes scenes)
            {
                return true;
            }

            TimeSpan position = PositionProp?.GetValue(__instance) is TimeSpan ts ? ts : TimeSpan.Zero;
            int width = Math.Max(1, timeline.VideoInfo.Width);
            int height = Math.Max(1, timeline.VideoInfo.Height);
            int frame = timeline.VideoInfo.GetFrameFrom(position);
            TimeSpan frameTime = timeline.VideoInfo.GetTimeFrom(frame);

            HdrExportRenderTargetPatch.BeginExport();
            try
            {
                var scene = new Scene(timeline, scenes, Array.Empty<Guid>());
                var timelineSource = Activator.CreateInstance(
                    TimelineSourceType,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new object?[] { devicesAndContext, scene, null },
                    null) as IDisposable;

                if (timelineSource == null)
                    return true;

                using (timelineSource)
                {
                    var fp16Props = new BitmapProperties1(
                        new Vortice.DCommon.PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
                        96.0f,
                        96.0f,
                        BitmapOptions.Target);

                    var dc = devicesAndContext.DeviceContext;
                    using var fp16Target = dc.CreateBitmap(new SizeI(width, height), IntPtr.Zero, width * 8, fp16Props);

                    TimelineSourceUpdateMethod.Invoke(timelineSource, new object[] { frameTime, TimelineSourceUsage.Exporting });
                    if (TimelineSourceOutputProp.GetValue(timelineSource) is not ID2D1Image outputImage)
                        return true;

                    dc.Target = fp16Target;
                    dc.BeginDraw();
                    try
                    {
                        dc.Clear(new Color4(0.0f, 0.0f, 0.0f, alpha ? 0.0f : 1.0f));
                        dc.DrawImage(outputImage, new Vector2(width / 2.0f, height / 2.0f));
                    }
                    finally
                    {
                        dc.EndDraw();
                        dc.Target = null;
                    }

                    __result = SdrImageExporter.CreateToneMappedSdrBitmap(devicesAndContext, fp16Target, alpha);
                    return false;
                }
            }
            finally
            {
                HdrExportRenderTargetPatch.EndExport();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][SdrImgPatch] Prefix fallback due to exception: {ex}");
            return true;
        }
    }
}
