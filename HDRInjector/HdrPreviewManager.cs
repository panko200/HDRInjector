using System;
using System.Threading;
using HDRInjector.Patches;
using HDRInjector.Settings;

namespace HDRInjector;

public static class HdrPreviewManager
{
    private static volatile bool previewScaleInitialized;
    private static float currentSdrWhiteScale = 1.0f;

    /// <summary>Current SDR reference white scale (SDR white nits / 80).</summary>
    public static float CurrentSdrWhiteScale => Volatile.Read(ref currentSdrWhiteScale);

    public static void SetSdrWhiteScale(float scale)
    {
        float clamped = Math.Max(0.01f, scale);
        Volatile.Write(ref currentSdrWhiteScale, clamped);
        previewScaleInitialized = true;
    }

    public static float GetPreviewSdrWhiteScale()
    {
        if (!previewScaleInitialized)
        {
            float probed = SdrWhiteLevelHelper.GetScaleForPrimaryMonitor();
            Volatile.Write(ref currentSdrWhiteScale, Math.Max(0.01f, probed));
            previewScaleInitialized = true;
        }
        return Volatile.Read(ref currentSdrWhiteScale);
    }

    public static float GetActiveSdrWhiteScale()
    {
        return HdrExportRenderTargetPatch.IsActive
            ? HdrInjectorSettings.Default.GetEffectiveExportSdrWhiteScale()
            : GetPreviewSdrWhiteScale();
    }

    public static float GetActiveSdrWhiteNits() => 80.0f * GetActiveSdrWhiteScale();
}

