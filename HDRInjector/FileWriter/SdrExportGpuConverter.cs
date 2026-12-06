using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HDRInjector.Settings;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace HDRInjector.FileWriter;

/// <summary>
/// GPU-side HDR (FP16 extended sRGB) -> SDR (R8G8B8A8_UNorm) tone-mapping converter.
/// Mirrors <see cref="Models.HdrColorMath.ToneMapHdrLinearToSdrSrgb"/> on the GPU.
/// </summary>
internal sealed class SdrExportGpuConverter : IDisposable
{
    private readonly ID3D11ComputeShader shader;
    private readonly ID3D11Buffer constantBuffer;

    private ID3D11Texture2D? inputTexture;
    private ID3D11ShaderResourceView? inputSrv;
    private ID3D11Texture2D? outputTexture;
    private ID3D11UnorderedAccessView? outputUav;
    private ID3D11Texture2D? staging;
    private int width;
    private int height;

    public SdrExportGpuConverter(ID3D11Device device)
    {
        if (device == null)
            throw new ArgumentNullException(nameof(device));

        shader = device.CreateComputeShader(LoadShader());
        constantBuffer = device.CreateBuffer(32, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
    }

    private static byte[] LoadShader()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("HDRInjector.Shaders.HdrToSdrConvertCS.cso")
            ?? throw new FileNotFoundException("HdrToSdrConvertCS.cso not found in embedded resources.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private void EnsureResources(ID3D11Device device, int newWidth, int newHeight)
    {
        if (inputTexture != null && inputSrv != null && outputTexture != null && outputUav != null && staging != null
            && width == newWidth && height == newHeight)
        {
            return;
        }

        inputSrv?.Dispose();
        inputTexture?.Dispose();
        outputUav?.Dispose();
        outputTexture?.Dispose();
        staging?.Dispose();

        width = newWidth;
        height = newHeight;

        var inputDesc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        inputTexture = device.CreateTexture2D(inputDesc);
        inputSrv = device.CreateShaderResourceView(inputTexture);

        var outputDesc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.UnorderedAccess,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        outputTexture = device.CreateTexture2D(outputDesc);
        outputUav = device.CreateUnorderedAccessView(outputTexture);

        var stagingDesc = outputDesc;
        stagingDesc.Usage = ResourceUsage.Staging;
        stagingDesc.BindFlags = BindFlags.None;
        stagingDesc.CPUAccessFlags = CpuAccessFlags.Read;
        staging = device.CreateTexture2D(stagingDesc);
    }

    public unsafe void ConvertToRgba8(
        ID3D11Texture2D source,
        float sdrWhiteScale,
        SdrToneMapOperator op,
        float sourcePeakNits,
        float exposureEv,
        bool preserveAlpha,
        bool premultiplyOut,
        byte[] destination)
    {
        if (source == null)
            throw new ArgumentNullException(nameof(source));

        var device = source.Device ?? throw new InvalidOperationException("Source texture device is unavailable.");
        var context = device.ImmediateContext ?? throw new InvalidOperationException("D3D11 immediate context is unavailable.");

        var desc = source.Description;
        EnsureResources(device, desc.Width, desc.Height);

        int requiredBytes = width * height * 4;
        if (destination.Length < requiredBytes)
            throw new ArgumentException($"Destination buffer too small: need {requiredBytes}, got {destination.Length}.", nameof(destination));

        context.CopyResource(inputTexture!, source);

        var cbMapped = context.Map(constantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            Marshal.WriteInt32(cbMapped.DataPointer, 0, BitConverter.SingleToInt32Bits(Math.Max(0.01f, sdrWhiteScale)));
            Marshal.WriteInt32(cbMapped.DataPointer, 4, BitConverter.SingleToInt32Bits((float)(int)op));
            Marshal.WriteInt32(cbMapped.DataPointer, 8, BitConverter.SingleToInt32Bits(Math.Clamp(sourcePeakNits, 100.0f, 10000.0f)));
            Marshal.WriteInt32(cbMapped.DataPointer, 12, BitConverter.SingleToInt32Bits(Math.Clamp(exposureEv, -4.0f, 4.0f)));
            Marshal.WriteInt32(cbMapped.DataPointer, 16, BitConverter.SingleToInt32Bits(preserveAlpha ? 1.0f : 0.0f));
            Marshal.WriteInt32(cbMapped.DataPointer, 20, BitConverter.SingleToInt32Bits(premultiplyOut ? 1.0f : 0.0f));
            Marshal.WriteInt32(cbMapped.DataPointer, 24, 0);
            Marshal.WriteInt32(cbMapped.DataPointer, 28, 0);
        }
        finally
        {
            context.Unmap(constantBuffer, 0);
        }

        context.CSSetShader(shader);
        context.CSSetConstantBuffer(0, constantBuffer);
        context.CSSetShaderResource(0, inputSrv);
        context.CSSetUnorderedAccessView(0, outputUav);
        context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);

        context.CSSetShaderResources(0, new ID3D11ShaderResourceView[] { null! });
        context.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[] { null! });
        context.CSSetShader(null);

        context.CopyResource(staging!, outputTexture!);

        var mapped = context.Map(staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int dstStride = width * 4;
            byte* srcBase = (byte*)mapped.DataPointer;
            fixed (byte* dstBase = destination)
            {
                if (mapped.RowPitch == dstStride)
                {
                    Buffer.MemoryCopy(srcBase, dstBase, requiredBytes, requiredBytes);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + y * mapped.RowPitch,
                            dstBase + y * dstStride,
                            dstStride,
                            dstStride);
                    }
                }
            }
        }
        finally
        {
            context.Unmap(staging!, 0);
        }
    }

    public void Dispose()
    {
        staging?.Dispose();
        outputUav?.Dispose();
        outputTexture?.Dispose();
        inputSrv?.Dispose();
        inputTexture?.Dispose();
        constantBuffer.Dispose();
        shader.Dispose();
    }
}
