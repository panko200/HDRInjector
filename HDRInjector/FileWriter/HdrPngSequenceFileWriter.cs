using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using HDRInjector.FileSource;
using HDRInjector.Patches;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace HDRInjector.FileWriter;

/// <summary>
/// 16bit HDR 連番 PNG + 16bit PCM WAV 書き出しライター。
/// </summary>
public sealed class HdrPngSequenceFileWriter : IVideoFileWriter3, IVideoFileWriter2, IVideoFileWriter, IDisposable
{
    private readonly string outputDir;
    private readonly VideoInfo videoInfo;
    private readonly HdrPngSequenceWriterSettings settings;

    private ID3D11Texture2D? staging;
    private int lastWidth;
    private int lastHeight;
    private int frameIndex;
    private FileStream? wavStream;
    private long wavDataBytes;
    private bool disposed;

    public VideoFileWriterSupportedStreams SupportedStreams => settings.WriteWavAudio
        ? VideoFileWriterSupportedStreams.Video | VideoFileWriterSupportedStreams.Audio
        : VideoFileWriterSupportedStreams.Video;

    public bool IsGpuFrameSupported => true;

    public HdrPngSequenceFileWriter(string outputDir, VideoInfo videoInfo, HdrPngSequenceWriterSettings settings)
    {
        this.outputDir = outputDir;
        this.videoInfo = videoInfo;
        this.settings = settings;

        if (!Directory.Exists(outputDir))
            Directory.CreateDirectory(outputDir);

        if (settings.WriteWavAudio)
            InitializeWavStream();
    }

    private void InitializeWavStream()
    {
        string wavPath = Path.Combine(outputDir, "audio.wav");
        wavStream = new FileStream(wavPath, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> header = stackalloc byte[44];
        int sampleRate = Math.Max(1, videoInfo.Hz);
        short channels = 2;
        short bitsPerSample = 16;
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));

        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], 36);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], (ushort)bitsPerSample);
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], 0);
        wavStream.Write(header);
    }

    public void WriteVideo(ID2D1Bitmap1 frame)
    {
        if (disposed) throw new ObjectDisposedException(nameof(HdrPngSequenceFileWriter));

        using var surface = frame.Surface;
        using var source = surface.QueryInterface<ID3D11Texture2D>();
        var desc = source.Description;
        if (desc.Format != Format.R16G16B16A16_Float)
            throw new InvalidOperationException($"HDR PNG出力にはFP16フレームが必要ですが、実際のフォーマットは {desc.Format} です。");

        EnsureStaging(source, desc);
        var context = source.Device.ImmediateContext;
        context.CopyResource(staging!, source);

        var mapped = context.Map(staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            string filePath = Path.Combine(outputDir, $"{frameIndex:D6}.png");
            HdrPngCodec.WriteHdrPngFromFp16(
                filePath,
                mapped.DataPointer,
                mapped.RowPitch,
                desc.Width,
                desc.Height,
                settings.IncludeAlpha,
                HdrPreviewManager.GetActiveSdrWhiteScale(),
                settings.TransferFunction,
                settings.MasteringMaxNits,
                settings.MasteringMinNits,
                CompressionLevel.Fastest);
            frameIndex++;
        }
        finally
        {
            context.Unmap(staging!, 0);
        }
    }

    public void WriteVideo(byte[] frame)
    {
        throw new NotSupportedException("HDR PNG sequence writer requires the GPU/FP16 frame path (IVideoFileWriter3).");
    }

    public void WriteAudio(float[] samples)
    {
        if (disposed || wavStream == null || samples.Length == 0)
            return;

        byte[] pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            float s = Math.Clamp(samples[i], -1.0f, 1.0f);
            short v = (short)MathF.Round(s * 32767.0f);
            pcm[i * 2] = (byte)(v & 0xFF);
            pcm[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        wavStream.Write(pcm, 0, pcm.Length);
        wavDataBytes += pcm.Length;
    }

    private void EnsureStaging(ID3D11Texture2D source, Texture2DDescription desc)
    {
        if (staging != null && lastWidth == desc.Width && lastHeight == desc.Height)
            return;

        staging?.Dispose();
        staging = source.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        });
        lastWidth = desc.Width;
        lastHeight = desc.Height;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        HdrExportRenderTargetPatch.EndExport();

        try
        {
            if (wavStream != null)
            {
                wavStream.Flush();
                if (wavStream.CanSeek)
                {
                    uint dataSize = (uint)Math.Min(wavDataBytes, uint.MaxValue - 36);
                    Span<byte> sizeBuf = stackalloc byte[4];
                    wavStream.Position = 4;
                    BinaryPrimitives.WriteUInt32LittleEndian(sizeBuf, 36 + dataSize);
                    wavStream.Write(sizeBuf);
                    wavStream.Position = 40;
                    BinaryPrimitives.WriteUInt32LittleEndian(sizeBuf, dataSize);
                    wavStream.Write(sizeBuf);
                }
                wavStream.Dispose();
                wavStream = null;
            }
        }
        catch { }

        try { staging?.Dispose(); } catch { }
        staging = null;
    }
}
