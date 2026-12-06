using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace HDRInjector.Effects;

/// <summary>
/// SDR 素材のハイライトを HDR 輝度域へ自然に拡張する逆トーンマップ D2D カスタムシェーダー。
/// </summary>
internal sealed class SdrToHdrExpandCustomEffect : D2D1CustomShaderEffectBase
{
    public float PeakBoost { set => SetValue((int)Props.PeakBoost, Math.Clamp(value, 1.0f, 10.0f)); }
    public float Threshold { set => SetValue((int)Props.Threshold, Math.Clamp(value, 0.05f, 0.99f)); }
    public float Knee { set => SetValue((int)Props.Knee, Math.Clamp(value, 0.0f, 1.0f)); }
    public float SaturationBoost { set => SetValue((int)Props.SaturationBoost, Math.Clamp(value, 0.5f, 2.0f)); }

    public SdrToHdrExpandCustomEffect(IGraphicsDevicesAndContext devices) : base(Create<EffectImpl>(devices))
    {
        Patches.DrawingEffectClampPatch.SetPrecision16Float(this);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConstantBuffer
    {
        public float PeakBoost;
        public float Threshold;
        public float Knee;
        public float SaturationBoost;
    }

    private enum Props
    {
        PeakBoost = 0,
        Threshold = 1,
        Knee = 2,
        SaturationBoost = 3
    }

    [CustomEffect(1)]
    private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
    {
        private ConstantBuffer constants = new()
        {
            PeakBoost = 2.0f,
            Threshold = 0.65f,
            Knee = 0.5f,
            SaturationBoost = 1.1f
        };

        private static byte[] LoadShader()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("HDRInjector.Shaders.SdrToHdrExpandShader.cso");
            if (stream == null)
                throw new FileNotFoundException("SdrToHdrExpandShader.cso not found in embedded resources");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        public EffectImpl() : base(LoadShader()) { }

        public override void SetDrawInfo(ID2D1DrawInfo drawInfo)
        {
            drawInformation = drawInfo;
            drawInformation.SetPixelShader(GUID_PixelShader, PixelOptions.None);
            try
            {
                drawInformation.SetOutputBuffer((BufferPrecision)4, ChannelDepth.Four);
            }
            catch
            {
                // Fallback to default precision if unavailable.
            }

            for (int i = 0; i < GetInputCount(); i++)
            {
                drawInformation.SetInputDescription(i, new InputDescription
                {
                    Filter = Filter.MinMagMipLinear,
                    LevelOfDetailCount = 1
                });
            }
        }

        protected override void UpdateConstants()
        {
            drawInformation?.SetPixelShaderConstantBuffer(constants);
        }

        public override void MapInputRectsToOutputRect(RawRect[] inputRects, RawRect[] inputOpaqueSubRects, out RawRect outputRect, out RawRect outputOpaqueSubRect)
        {
            outputRect = inputRects.Length > 0 ? inputRects[0] : new RawRect();
            outputOpaqueSubRect = new RawRect();
        }

        public override void MapOutputRectToInputRects(RawRect outputRect, RawRect[] inputRects)
        {
            for (int i = 0; i < inputRects.Length; i++)
                inputRects[i] = outputRect;
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.PeakBoost)]
        public float PeakBoost
        {
            get => constants.PeakBoost;
            set { constants.PeakBoost = Math.Clamp(value, 1.0f, 10.0f); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.Threshold)]
        public float Threshold
        {
            get => constants.Threshold;
            set { constants.Threshold = Math.Clamp(value, 0.05f, 0.99f); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.Knee)]
        public float Knee
        {
            get => constants.Knee;
            set { constants.Knee = Math.Clamp(value, 0.0f, 1.0f); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.SaturationBoost)]
        public float SaturationBoost
        {
            get => constants.SaturationBoost;
            set { constants.SaturationBoost = Math.Clamp(value, 0.5f, 2.0f); UpdateConstants(); }
        }
    }
}
