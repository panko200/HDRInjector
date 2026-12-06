using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Numerics;
using Vortice;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace HDRInjector.Effects;

/// <summary>
/// YMM4's normal SDR (sRGB/Rec.709 transfer curve) image to linear RGB,
/// supporting real-time HDR / SDR tone-map preview / luminance heatmap modes.
/// </summary>
internal sealed class SrgbToLinearCustomEffect : D2D1CustomShaderEffectBase
{
    public float SdrWhiteScale
    {
        set => SetValue((int)Props.SdrWhiteScale, Math.Max(0.01f, value));
    }

    public float PreviewMode
    {
        set => SetValue((int)Props.PreviewMode, value);
    }

    public float ToneMapOp
    {
        set => SetValue((int)Props.ToneMapOp, value);
    }

    public float SourcePeakNits
    {
        set => SetValue((int)Props.SourcePeakNits, Math.Clamp(value, 250.0f, 10000.0f));
    }

    public float ExposureEv
    {
        set => SetValue((int)Props.ExposureEv, Math.Clamp(value, -4.0f, 4.0f));
    }

    private enum Props
    {
        SdrWhiteScale = 0,
        PreviewMode = 1,
        ToneMapOp = 2,
        SourcePeakNits = 3,
        ExposureEv = 4,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConstantBuffer
    {
        public float SdrWhiteScale;
        public float PreviewMode;
        public float ToneMapOp;
        public float SourcePeakNits;
        public float ExposureEv;
        public float Padding0;
        public float Padding1;
        public float Padding2;
    }

    public SrgbToLinearCustomEffect(IGraphicsDevicesAndContext devices) : base(Create<EffectImpl>(devices))
    {
        Patches.DrawingEffectClampPatch.SetPrecision16Float(this);
    }

    [CustomEffect(1)]
    private sealed class EffectImpl : D2D1CustomShaderEffectImplBase<EffectImpl>
    {
        private static byte[] LoadShader()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("HDRInjector.Shaders.SrgbToLinearShader.cso");
            if (stream == null)
                throw new FileNotFoundException("SrgbToLinearShader.cso not found in embedded resources");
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
                // Let D2D choose a supported precision if explicit 16bpc is unavailable.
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

        private ConstantBuffer constants = new()
        {
            SdrWhiteScale = 1.0f,
            PreviewMode = 0.0f,
            ToneMapOp = 0.0f,
            SourcePeakNits = 1000.0f,
            ExposureEv = 0.0f,
        };

        [CustomEffectProperty(PropertyType.Float, (int)Props.SdrWhiteScale)]
        public float SdrWhiteScale
        {
            get => constants.SdrWhiteScale;
            set
            {
                constants.SdrWhiteScale = Math.Max(0.01f, value);
                UpdateConstants();
            }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.PreviewMode)]
        public float PreviewMode
        {
            get => constants.PreviewMode;
            set
            {
                constants.PreviewMode = value;
                UpdateConstants();
            }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.ToneMapOp)]
        public float ToneMapOp
        {
            get => constants.ToneMapOp;
            set
            {
                constants.ToneMapOp = value;
                UpdateConstants();
            }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.SourcePeakNits)]
        public float SourcePeakNits
        {
            get => constants.SourcePeakNits;
            set
            {
                constants.SourcePeakNits = Math.Clamp(value, 250.0f, 10000.0f);
                UpdateConstants();
            }
        }

        [CustomEffectProperty(PropertyType.Float, (int)Props.ExposureEv)]
        public float ExposureEv
        {
            get => constants.ExposureEv;
            set
            {
                constants.ExposureEv = Math.Clamp(value, -4.0f, 4.0f);
                UpdateConstants();
            }
        }

        protected override void UpdateConstants()
        {
            drawInformation?.SetPixelShaderConstantBuffer(constants);
        }

        public override void MapInputRectsToOutputRect(
            RawRect[] inputRects,
            RawRect[] inputOpaqueSubRects,
            out RawRect outputRect,
            out RawRect outputOpaqueSubRect)
        {
            outputRect = inputRects.Length > 0 ? inputRects[0] : new RawRect();
            outputOpaqueSubRect = new RawRect();
        }

        public override void MapOutputRectToInputRects(RawRect outputRect, RawRect[] inputRects)
        {
            for (int i = 0; i < inputRects.Length; i++)
                inputRects[i] = outputRect;
        }
    }
}
