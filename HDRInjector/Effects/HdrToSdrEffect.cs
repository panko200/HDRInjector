using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using HDRInjector.Settings;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;

namespace HDRInjector.Effects;

[VideoEffect("HDR→SDR トーンマップ変換", new string[] { "描画", "エフェクト", "HDR", "色調補正" }, new string[] { "hdr", "sdr", "hdrtosdr", "tonemap", "bt2390", "aces", "hable", "トーンマップ", "変換" })]
public class HdrToSdrEffect : VideoEffectBase
{
    private SdrToneMapOperator toneMapOperator = SdrToneMapOperator.Bt2390;

    public override string Label =>
        $"HDR→SDR 変換 ({GetOperatorShortName(ToneMapOperator)}, {SourcePeakNits.GetValue(0, 1, 30):F0}nit, {Strength.GetValue(0, 1, 30):F0}%)";

    [Display(Name = "トーンマップ方式", Description = "HDR 高輝度を SDR 範囲へ圧縮するアルゴリズムを選択します", Order = 10)]
    [EnumComboBox]
    public SdrToneMapOperator ToneMapOperator
    {
        get => toneMapOperator;
        set => Set(ref toneMapOperator, value);
    }

    [Display(Name = "入力ピーク輝度 (nit)", Description = "元コンテンツの想定最大輝度 (高いほどハイライトをより大きく圧縮します / 標準: 1000 nit)", Order = 20)]
    [AnimationSlider("F0", "nit", 250.0, 10000.0)]
    public Animation SourcePeakNits { get; } = new Animation(1000.0, 250.0, 10000.0);

    [Display(Name = "変換前露出 (EV)", Description = "トーンマップ適用前の明るさ調整 (-4.0 EV 〜 +4.0 EV)", Order = 30)]
    [AnimationSlider("F1", "EV", -4.0, 4.0)]
    public Animation ExposureEv { get; } = new Animation(0.0, -4.0, 4.0);

    [Display(Name = "適用度 (%)", Description = "0% で無変換、100% で完全に SDR トーンマップ済み映像を出力します", Order = 40)]
    [AnimationSlider("F0", "%", 0.0, 100.0)]
    public Animation Strength { get; } = new Animation(100.0, 0.0, 100.0);

    private static string GetOperatorShortName(SdrToneMapOperator op) => op switch
    {
        SdrToneMapOperator.SoftShoulder => "SoftShoulder",
        SdrToneMapOperator.Hable => "Hable",
        SdrToneMapOperator.Aces => "ACES",
        _ => "BT.2390"
    };

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
    {
        return Array.Empty<string>();
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return SourcePeakNits;
        yield return ExposureEv;
        yield return Strength;
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
    {
        return new HdrToSdrEffectProcessor(devices, this);
    }
}

public class HdrToSdrEffectProcessor : VideoEffectProcessorBase
{
    private readonly HdrToSdrEffect item;
    private HdrToSdrCustomEffect? hdrToSdrShader;
    private bool isFirstUpdate = true;
    private float lastSdrWhiteNits;
    private SdrToneMapOperator lastOperator;
    private double lastSourcePeakNits;
    private double lastExposureEv;
    private double lastStrength;

    public HdrToSdrEffectProcessor(IGraphicsDevicesAndContext devices, HdrToSdrEffect item) : base(devices)
    {
        this.item = item;
    }

    protected override ID2D1Image? CreateEffect(IGraphicsDevicesAndContext devices)
    {
        hdrToSdrShader = new HdrToSdrCustomEffect(devices);
        disposer.Collect(hdrToSdrShader);

        var output = hdrToSdrShader.Output;
        disposer.Collect(output);
        return output;
    }

    protected override void setInput(ID2D1Image? input)
    {
        hdrToSdrShader?.SetInput(0, input, (RawBool)true);
    }

    protected override void ClearEffectChain()
    {
        hdrToSdrShader?.SetInput(0, null, (RawBool)true);
    }

    public override DrawDescription Update(EffectDescription effectDescription)
    {
        if (IsPassThroughEffect || hdrToSdrShader == null)
            return effectDescription.DrawDescription;

        int frame = effectDescription.ItemPosition.Frame;
        int length = effectDescription.ItemDuration.Frame;
        int fps = effectDescription.FPS;

        float sdrWhiteNits = HdrPreviewManager.GetActiveSdrWhiteNits();
        SdrToneMapOperator op = item.ToneMapOperator;
        double peakNits = item.SourcePeakNits.GetValue(frame, length, fps);
        double exposureEv = item.ExposureEv.GetValue(frame, length, fps);
        double strength = item.Strength.GetValue(frame, length, fps) / 100.0;

        if (isFirstUpdate
            || MathF.Abs(lastSdrWhiteNits - sdrWhiteNits) > 0.1f
            || lastOperator != op
            || Math.Abs(lastSourcePeakNits - peakNits) > 0.1
            || Math.Abs(lastExposureEv - exposureEv) > 0.001
            || Math.Abs(lastStrength - strength) > 0.001)
        {
            hdrToSdrShader.SdrWhiteNits = sdrWhiteNits;
            hdrToSdrShader.ToneMapOp = (float)(int)op;
            hdrToSdrShader.SourcePeakNits = (float)peakNits;
            hdrToSdrShader.ExposureEv = (float)exposureEv;
            hdrToSdrShader.Strength = (float)strength;

            lastSdrWhiteNits = sdrWhiteNits;
            lastOperator = op;
            lastSourcePeakNits = peakNits;
            lastExposureEv = exposureEv;
            lastStrength = strength;
            isFirstUpdate = false;
        }

        return effectDescription.DrawDescription;
    }
}
