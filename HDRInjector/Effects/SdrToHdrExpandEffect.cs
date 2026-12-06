using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;

namespace HDRInjector.Effects;

[VideoEffect("SDR→HDR ハイライト拡張 (逆トーンマップ)", new string[] { "描画", "エフェクト", "HDR", "色調補正" }, new string[] { "hdr", "sdr", "expand", "inverse", "逆トーンマップ", "ハイライト" })]
public class SdrToHdrExpandEffect : VideoEffectBase
{
    public override string Label => $"SDR→HDR 拡張 ({PeakBoost.GetValue(0, 1, 30):F1}x / 閾値:{Threshold.GetValue(0, 1, 30):F0}%)";

    [Display(Name = "ハイライト倍率", Description = "しきい値を超えた明部を SDR 白の何倍まで持ち上げるか (1.0: 無効 〜 10.0x)", Order = 10)]
    [AnimationSlider("F1", "x", 1.0, 10.0)]
    public Animation PeakBoost { get; } = new Animation(2.0, 1.0, 10.0);

    [Display(Name = "拡張しきい値 (%)", Description = "これより明るいリニア輝度だけを拡張します (中間調・肌色を保護)", Order = 20)]
    [AnimationSlider("F0", "%", 10.0, 99.0)]
    public Animation Threshold { get; } = new Animation(65.0, 10.0, 99.0);

    [Display(Name = "ニー (滑らかさ %)", Description = "ハイライトの立ち上がりカーブの滑らかさ", Order = 30)]
    [AnimationSlider("F0", "%", 0.0, 100.0)]
    public Animation Knee { get; } = new Animation(50.0, 0.0, 100.0);

    [Display(Name = "ハイライト彩度 (%)", Description = "拡張されたハイライトの色鮮やかさ (標準: 110%)", Order = 40)]
    [AnimationSlider("F0", "%", 50.0, 200.0)]
    public Animation SaturationBoost { get; } = new Animation(110.0, 50.0, 200.0);

    public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription)
    {
        return Array.Empty<string>();
    }

    protected override IEnumerable<IAnimatable> GetAnimatables()
    {
        yield return PeakBoost;
        yield return Threshold;
        yield return Knee;
        yield return SaturationBoost;
    }

    public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
    {
        return new SdrToHdrExpandEffectProcessor(devices, this);
    }
}

public class SdrToHdrExpandEffectProcessor : VideoEffectProcessorBase
{
    private readonly SdrToHdrExpandEffect item;
    private SdrToHdrExpandCustomEffect? expandShader;
    private bool isFirstUpdate = true;
    private double lastPeakBoost;
    private double lastThreshold;
    private double lastKnee;
    private double lastSaturation;

    public SdrToHdrExpandEffectProcessor(IGraphicsDevicesAndContext devices, SdrToHdrExpandEffect item) : base(devices)
    {
        this.item = item;
    }

    protected override ID2D1Image? CreateEffect(IGraphicsDevicesAndContext devices)
    {
        expandShader = new SdrToHdrExpandCustomEffect(devices);
        disposer.Collect(expandShader);

        var output = expandShader.Output;
        disposer.Collect(output);
        return output;
    }

    protected override void setInput(ID2D1Image? input)
    {
        expandShader?.SetInput(0, input, (RawBool)true);
    }

    protected override void ClearEffectChain()
    {
        expandShader?.SetInput(0, null, (RawBool)true);
    }

    public override DrawDescription Update(EffectDescription effectDescription)
    {
        if (IsPassThroughEffect || expandShader == null)
            return effectDescription.DrawDescription;

        int frame = effectDescription.ItemPosition.Frame;
        int length = effectDescription.ItemDuration.Frame;
        int fps = effectDescription.FPS;

        double boost = item.PeakBoost.GetValue(frame, length, fps);
        double thresh = item.Threshold.GetValue(frame, length, fps) / 100.0;
        double knee = item.Knee.GetValue(frame, length, fps) / 100.0;
        double sat = item.SaturationBoost.GetValue(frame, length, fps) / 100.0;

        if (isFirstUpdate || Math.Abs(lastPeakBoost - boost) > 0.001 || Math.Abs(lastThreshold - thresh) > 0.001
            || Math.Abs(lastKnee - knee) > 0.001 || Math.Abs(lastSaturation - sat) > 0.001)
        {
            expandShader.PeakBoost = (float)boost;
            expandShader.Threshold = (float)thresh;
            expandShader.Knee = (float)knee;
            expandShader.SaturationBoost = (float)sat;

            lastPeakBoost = boost;
            lastThreshold = thresh;
            lastKnee = knee;
            lastSaturation = sat;
            isFirstUpdate = false;
        }

        return effectDescription.DrawDescription;
    }
}
