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
/// HDR 素材やグループ全体を 16bit Float 精度で自然な SDR ([0, 1]) へ変換する D2D カスタムシェーダー。
/// </summary>
internal sealed class HdrToSdrCustomEffect : D2D1CustomShaderEffectBase
{
    public float SdrWhiteNits { set => SetValue((int)Props.SdrWhiteNits, Math.Max(1.0f, value)); }
    public float ToneMapOp { set => SetValue((int)Props.ToneMapOp, Math.Clamp(value, 0.0f, 3.0f)); }
    public float SourcePeakNits { set => SetValue((int)Props.SourcePeakNits, Math.Clamp(value, 100.0f, 10000.0f)); }
    public float ExposureEv { set => SetValue((int)Props.ExposureEv, Math.Clamp(value, -4.0f, 4.0f)); }
    public float Strength { set => SetValue((int)Props.Strength, Math.Clamp(value, 0.0f, 1.0f)); }

    public HdrToSdrCustomEffect(IGraphicsDevicesAndContext devices) : base(Create<EffectImpl>(devices))
    {
        Patches.DrawingEffectClampPatch.SetPrecision16Float(this);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConstantBuffer
    {
        public float SdrWhiteNits;
        public float ToneMapOp;
        public float SourcePeakNits;
        public float ExposureEv;
        public float Strength;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    private enum Props
    {
        SdrWhiteNits = 0,
        ToneMapOp = 1,
        SourcePeakNits = 2,
        ExposureEv = 3,
        Strength = 4
    }

    [CustomEffect(1)]
    private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
    {
        private ConstantBuffer constants = new()
        {
            SdrWhiteNits = 203.0f,
            ToneMapOp = 0.0f,
            SourcePeakNits = 1000.0f,
            ExposureEv = 0.0f,
            Strength = 1.0f,
            Pad0 = 0.0f,
            Pad1 = 0.0f,
            Pad2 = 0.0f
        };

        private static byte[] LoadShader()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("HDRInjector.Shaders.HdrToSdrEffectShader.cso");
            if (stream == null)
                throw new FileNotFoundException("HdrToSdrEffectShader.cso not found in embedded resources");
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

        [CustomEffectProperty(PropertyType.Float, (int)Props.SdrWhiteNits)]
        public float SdrWhiteNits
        {
            get => constants.SdrWhiteNits;
            set { constants.SdrWhiteNits = Math.Max(1.0f, value); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.ToneMapOp)]
        public float ToneMapOp
        {
            get => constants.ToneMapOp;
            set { constants.ToneMapOp = Math.Clamp(value, 0.0f, 3.0f); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.SourcePeakNits)]
        public float SourcePeakNits
        {
            get => constants.SourcePeakNits;
            set { constants.SourcePeakNits = Math.Clamp(value, 100.0f, 10000.0f); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.ExposureEv)]
        public float ExposureEv
        {
            get => constants.ExposureEv;
            set { constants.ExposureEv = Math.Clamp(value, -4.0f, 4.0f); UpdateConstants(); }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.Strength)]
        public float Strength
        {
            get => constants.Strength;
            set { constants.Strength = Math.Clamp(value, 0.0f, 1.0f); UpdateConstants(); }
        }
    }
}
