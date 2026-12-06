using System;
using System.ComponentModel.DataAnnotations;
using YukkuriMovieMaker.Plugin;

namespace HDRInjector.Settings;

public enum HdrOutputTransfer
{
    Pq = 0,
    Hlg = 1
}

public enum HdrSdrWhiteMode
{
    MatchPreview = 0,
    Fixed203Nits = 1,
    Fixed100Nits = 2,
    Custom = 3
}

public enum HdrInputColorRangeMode
{
    StudioCompatPq = 0,
    AutoFromMetadata = 1,
    ForceLimited = 2,
    ForceFull = 3
}

public enum SdrToneMapOperator
{
    [Display(Name = "BT.2390 EETF (放送標準・自然)")]
    Bt2390 = 0,

    [Display(Name = "Soft Shoulder (SDR領域を完全維持)")]
    SoftShoulder = 1,

    [Display(Name = "Hable / Uncharted 2 (シネマティック)")]
    Hable = 2,

    [Display(Name = "ACES Filmic (高コントラスト)")]
    Aces = 3
}

public enum HdrPreviewDisplayMode
{
    Hdr = 0,
    SdrToneMap = 1,
    LuminanceHeatmap = 2
}

public enum HdrVideoCodec
{
    Hevc = 0,
    Av1 = 1
}

public enum UltraHdrGainMapMode
{
    RgbColor = 0,
    Luminance = 1
}

/// <summary>
/// HDRInjector 全体のHDR機能設定。
/// </summary>
public sealed class HdrInjectorSettings : SettingsBase<HdrInjectorSettings>
{
    private bool _enableHdr = true;
    private HdrSdrWhiteMode _exportSdrWhiteMode = HdrSdrWhiteMode.MatchPreview;
    private double _exportSdrWhiteNits = 203.0;
    private HdrOutputTransfer _hdrPngTransfer = HdrOutputTransfer.Pq;
    private UltraHdrGainMapMode _ultraHdrGainMapMode = UltraHdrGainMapMode.RgbColor;
    private HdrInputColorRangeMode _inputColorRangeMode = HdrInputColorRangeMode.StudioCompatPq;
    private bool _toneMapStandardImageSave = true;
    private SdrToneMapOperator _sdrToneMapOperator = SdrToneMapOperator.Bt2390;
    private double _sdrToneMapPeakNits = 1000.0;
    private double _sdrToneMapExposureEv = 0.0;
    private HdrPreviewDisplayMode _previewDisplayMode = HdrPreviewDisplayMode.Hdr;

    public override SettingsCategory Category => SettingsCategory.None;

    public override string Name => "HDRInjector";

    public override bool HasSettingView => true;

    public override object? SettingView => new HdrInjectorSettingsView { DataContext = this };

    /// <summary>
    /// HDRInjectorのグローバルHDR描画・HDR動画入力機能を有効にします。
    /// 無効にすると、HDR関連のグローバルHarmonyパッチを適用せず、
    /// YMM4本来のSDR描画経路で起動します。
    /// </summary>
    public bool EnableHdr
    {
        get => _enableHdr;
        set => Set(ref _enableHdr, value);
    }

    public HdrSdrWhiteMode ExportSdrWhiteMode
    {
        get => _exportSdrWhiteMode;
        set => Set(ref _exportSdrWhiteMode, value);
    }

    public double ExportSdrWhiteNits
    {
        get => _exportSdrWhiteNits;
        set => Set(ref _exportSdrWhiteNits, Math.Clamp(value, 80.0, 1000.0));
    }

    public HdrOutputTransfer HdrPngTransfer
    {
        get => _hdrPngTransfer;
        set => Set(ref _hdrPngTransfer, value);
    }

    public UltraHdrGainMapMode UltraHdrGainMapMode
    {
        get => _ultraHdrGainMapMode;
        set => Set(ref _ultraHdrGainMapMode, value);
    }

    public HdrInputColorRangeMode InputColorRangeMode
    {
        get => _inputColorRangeMode;
        set => Set(ref _inputColorRangeMode, value);
    }

    public bool ToneMapStandardImageSave
    {
        get => _toneMapStandardImageSave;
        set => Set(ref _toneMapStandardImageSave, value);
    }

    public HdrPreviewDisplayMode PreviewDisplayMode
    {
        get => _previewDisplayMode;
        set
        {
            if (Set(ref _previewDisplayMode, value))
                Patches.HdrPlayerDrawPatch.RequestRedrawAll();
        }
    }

    public SdrToneMapOperator SdrToneMapOperator
    {
        get => _sdrToneMapOperator;
        set
        {
            if (Set(ref _sdrToneMapOperator, value) && _previewDisplayMode == HdrPreviewDisplayMode.SdrToneMap)
                Patches.HdrPlayerDrawPatch.RequestRedrawAll();
        }
    }

    public double SdrToneMapPeakNits
    {
        get => _sdrToneMapPeakNits;
        set
        {
            if (Set(ref _sdrToneMapPeakNits, Math.Clamp(value, 250.0, 10000.0)) && _previewDisplayMode == HdrPreviewDisplayMode.SdrToneMap)
                Patches.HdrPlayerDrawPatch.RequestRedrawAll();
        }
    }

    public double SdrToneMapExposureEv
    {
        get => _sdrToneMapExposureEv;
        set
        {
            if (Set(ref _sdrToneMapExposureEv, Math.Clamp(value, -2.0, 2.0)) && _previewDisplayMode == HdrPreviewDisplayMode.SdrToneMap)
                Patches.HdrPlayerDrawPatch.RequestRedrawAll();
        }
    }

    public bool ResolveEffectiveFullRange(FileSource.HdrInfo hdrInfo)
    {
        return InputColorRangeMode switch
        {
            HdrInputColorRangeMode.ForceFull => true,
            HdrInputColorRangeMode.ForceLimited => false,
            HdrInputColorRangeMode.AutoFromMetadata => hdrInfo.ColorRange == FileSource.HdrColorRange.Full,
            _ => hdrInfo.TransferFunction != FileSource.HdrTransferFunction.Pq
                 && hdrInfo.ColorRange == FileSource.HdrColorRange.Full,
        };
    }

    public float GetEffectiveExportSdrWhiteScale()
    {
        return ExportSdrWhiteMode switch
        {
            HdrSdrWhiteMode.Fixed203Nits => 203.0f / 80.0f,
            HdrSdrWhiteMode.Fixed100Nits => 100.0f / 80.0f,
            HdrSdrWhiteMode.Custom => (float)(Math.Clamp(ExportSdrWhiteNits, 80.0, 1000.0) / 80.0),
            _ => HdrPreviewManager.GetPreviewSdrWhiteScale(),
        };
    }

    public override void Initialize()
    {
    }
}
