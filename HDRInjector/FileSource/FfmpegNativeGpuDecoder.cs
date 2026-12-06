using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;
using HDRInjector.Settings;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using VorticeD3D11Device = Vortice.Direct3D11.ID3D11Device;
using VorticeD3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;
using VorticeD3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using VorticeD3D11ComputeShader = Vortice.Direct3D11.ID3D11ComputeShader;
using VorticeD3D11Buffer = Vortice.Direct3D11.ID3D11Buffer;
using VorticeD3D11SamplerState = Vortice.Direct3D11.ID3D11SamplerState;
using VorticeD3D11ShaderResourceView = Vortice.Direct3D11.ID3D11ShaderResourceView;
using VorticeD3D11UnorderedAccessView = Vortice.Direct3D11.ID3D11UnorderedAccessView;

namespace HDRInjector.FileSource;

/// <summary>
/// FFmpeg native API + D3D11VA zero-copy GPU decoder for 10-bit HDR video.
/// Features time-based seeking (with AVStream.start_time), EOF B-frame draining,
/// single-frame GPU shader dispatch on catch-up/seek, and a 6-slot D2D ring cache.
/// </summary>
internal sealed unsafe class FfmpegNativeGpuDecoder : IDisposable
{
    private const int AvErrorEagain = -11;
    private const long AvNoptsValue = unchecked((long)0x8000000000000000);
    private const int D2DRingSize = 6;

    // Cached ABI offsets from FFmpeg.AutoGen
    private static readonly int OffsetFormatCtxNbStreams = (int)Marshal.OffsetOf<AVFormatContext>("nb_streams");
    private static readonly int OffsetFormatCtxStreams = (int)Marshal.OffsetOf<AVFormatContext>("streams");
    private static readonly int OffsetFormatCtxStartTime = (int)Marshal.OffsetOf<AVFormatContext>("start_time");
    private static readonly int OffsetStreamCodecPar = (int)Marshal.OffsetOf<AVStream>("codecpar");
    private static readonly int OffsetStreamTimeBase = (int)Marshal.OffsetOf<AVStream>("time_base");
    private static readonly int OffsetStreamStartTime = (int)Marshal.OffsetOf<AVStream>("start_time");
    private static readonly int OffsetStreamDiscard = (int)Marshal.OffsetOf<AVStream>("discard");
    private static readonly int OffsetCodecParType = (int)Marshal.OffsetOf<AVCodecParameters>("codec_type");
    private static readonly int OffsetCodecParId = (int)Marshal.OffsetOf<AVCodecParameters>("codec_id");
    private static readonly int OffsetCodecParWidth = (int)Marshal.OffsetOf<AVCodecParameters>("width");
    private static readonly int OffsetCodecParHeight = (int)Marshal.OffsetOf<AVCodecParameters>("height");
    private static readonly int OffsetCodecId = (int)Marshal.OffsetOf<AVCodec>("id");
    private static readonly int OffsetCodecCtxHwDevice = (int)Marshal.OffsetOf<AVCodecContext>("hw_device_ctx");
    private static readonly int OffsetCodecCtxGetFormat = (int)Marshal.OffsetOf<AVCodecContext>("get_format");
    private static readonly int OffsetPacketStreamIndex = (int)Marshal.OffsetOf<AVPacket>("stream_index");
    private static readonly int OffsetFrameData = (int)Marshal.OffsetOf<AVFrame>("data");
    private static readonly int OffsetFrameWidth = (int)Marshal.OffsetOf<AVFrame>("width");
    private static readonly int OffsetFrameHeight = (int)Marshal.OffsetOf<AVFrame>("height");
    private static readonly int OffsetFrameFormat = (int)Marshal.OffsetOf<AVFrame>("format");
    private static readonly int OffsetFramePts = (int)Marshal.OffsetOf<AVFrame>("pts");
    private static readonly int OffsetFrameBestEffortTs = (int)Marshal.OffsetOf<AVFrame>("best_effort_timestamp");
    private static readonly int OffsetHwDeviceCtxHwCtx = (int)Marshal.OffsetOf<AVHWDeviceContext>("hwctx");
    private static readonly int OffsetHwConfigPixFmt = (int)Marshal.OffsetOf<AVCodecHWConfig>("pix_fmt");
    private static readonly int OffsetHwConfigMethods = (int)Marshal.OffsetOf<AVCodecHWConfig>("methods");
    private static readonly int OffsetHwConfigDeviceType = (int)Marshal.OffsetOf<AVCodecHWConfig>("device_type");

    private static readonly object RootLock = new();
    private static readonly object D3D11ContextLock = new();
    private static readonly List<IntPtr> RootedHandles = new();
    private static IntPtr AvFormatHandle;
    private static IntPtr AvCodecHandle;
    private static IntPtr AvUtilHandle;

    private static readonly object P010ShaderLock = new();
    private static byte[]? P010ShaderBytecode;

    private readonly string inputFile;
    private readonly IntPtr ymmDevicePtr;
    private readonly ID2D1DeviceContext6 d2dContext;
    private VorticeD3D11Device? d3dDevice;
    private VorticeD3D11DeviceContext? d3dContext;

    private readonly AvFormatOpenInputDelegate openInput;
    private readonly AvFormatFindStreamInfoDelegate findStreamInfo;
    private readonly AvFormatReadFrameDelegate readFrame;
    private readonly AvFormatCloseInputDelegate closeInput;
    private readonly AvCodecAllocContext3Delegate allocCodecContext;
    private readonly AvCodecFreeContextDelegate freeCodecContext;
    private readonly AvCodecParametersToContextDelegate parametersToContext;
    private readonly AvCodecOpen2Delegate openCodec;
    private readonly AvCodecSendPacketDelegate sendPacket;
    private readonly AvCodecReceiveFrameDelegate receiveFrame;
    private readonly AvPacketAllocDelegate packetAlloc;
    private readonly AvPacketFreeDelegate packetFree;
    private readonly AvPacketUnrefDelegate packetUnref;
    private readonly AvFrameAllocDelegate frameAlloc;
    private readonly AvFrameFreeDelegate frameFree;
    private readonly AvFrameUnrefDelegate frameUnref;
    private readonly AvFrameMoveRefDelegate frameMoveRef;
    private readonly AvHwDeviceFindTypeByNameDelegate findHwType;
    private readonly AvHwDeviceCtxAllocDelegate hwDeviceCtxAlloc;
    private readonly AvHwDeviceCtxInitDelegate hwDeviceCtxInit;
    private readonly AvBufferRefDelegate bufferRef;
    private readonly AvBufferUnrefDelegate bufferUnref;
    private readonly AvCodecFlushBuffersDelegate flushCodecBuffers;
    private readonly AvSeekFrameDelegate seekFrame;

    // Instance-rooted delegate prevents GC collection across multiple simultaneous decoders.
    private AvGetFormatDelegate? instanceGetFormatDelegate;

    private IntPtr formatContext;
    private IntPtr codecContext;
    private IntPtr packet;
    private IntPtr frame;
    private IntPtr candidateFrame;
    private IntPtr hwDeviceBufferRef;
    private IntPtr inputUrlPtr;
    private int videoStreamIndex;
    private readonly int hwPixFmt = (int)AVPixelFormat.AV_PIX_FMT_D3D11;
    private int timeBaseNum = 1;
    private int timeBaseDen = 1000000;
    private long streamStartTimePts = AvNoptsValue;
    private long formatStartTimeUs = AvNoptsValue;
    private bool hasPendingPacket;

    private double estimatedFrameDurationSec = 1.0 / 60.0;
    private bool hasDecodedAnyFrame;
    private double currentDecodedPtsSec = double.NaN;
    private double prevDecodedPtsSec = double.NaN;
    private bool eofReached;
    private double eofLastPtsSec = double.NaN;
    private ID2D1Bitmap1? lastDeliveredBitmap;
    private bool disposed;

    // Color parameters
    private int hdrTransferMode;    // 0 = PQ, 1 = HLG
    private int hdrColorRange;      // 0 = Limited, 1 = Full
    private int hdrColorPrimaries;  // 0 = BT.2020, 1 = DisplayP3, 2 = Rec.709
    private float hdrSdrWhiteNits = 80.0f;

    // GPU compute resources
    private VorticeD3D11ComputeShader? p010ToPipelineShader;
    private VorticeD3D11Buffer? p010ColorConstants;
    private VorticeD3D11SamplerState? linearSampler;
    private VorticeD3D11Texture2D? readableP010;
    private int readableWidth;
    private int readableHeight;
    private VorticeD3D11Texture2D? pooledComputeOutput;
    private VorticeD3D11ShaderResourceView? pooledYSrv;
    private VorticeD3D11ShaderResourceView? pooledUvSrv;
    private VorticeD3D11UnorderedAccessView? pooledUav;
    private int pooledWidth;
    private int pooledHeight;

    // 6-slot D2D output ring buffer with PTS and seek-generation metadata
    private readonly VorticeD3D11Texture2D?[] d2dRingTextures = new VorticeD3D11Texture2D?[D2DRingSize];
    private readonly ID2D1Bitmap1?[] d2dRingBitmaps = new ID2D1Bitmap1?[D2DRingSize];
    private readonly double[] d2dRingPtsSec = new double[D2DRingSize];
    private readonly bool[] d2dRingValid = new bool[D2DRingSize];
    private readonly int[] d2dRingGen = new int[D2DRingSize];
    private int ringGeneration;
    private int d2dRingIndex;
    private int d2dRingWidth;
    private int d2dRingHeight;

    private FfmpegNativeGpuDecoder(
        string inputFile,
        IntPtr ymmDevicePtr,
        ID2D1DeviceContext6 d2dContext,
        AvFormatOpenInputDelegate openInput,
        AvFormatFindStreamInfoDelegate findStreamInfo,
        AvFormatReadFrameDelegate readFrame,
        AvFormatCloseInputDelegate closeInput,
        AvCodecAllocContext3Delegate allocCodecContext,
        AvCodecFreeContextDelegate freeCodecContext,
        AvCodecParametersToContextDelegate parametersToContext,
        AvCodecOpen2Delegate openCodec,
        AvCodecSendPacketDelegate sendPacket,
        AvCodecReceiveFrameDelegate receiveFrame,
        AvPacketAllocDelegate packetAlloc,
        AvPacketFreeDelegate packetFree,
        AvPacketUnrefDelegate packetUnref,
        AvFrameAllocDelegate frameAlloc,
        AvFrameFreeDelegate frameFree,
        AvFrameUnrefDelegate frameUnref,
        AvFrameMoveRefDelegate frameMoveRef,
        AvHwDeviceFindTypeByNameDelegate findHwType,
        AvHwDeviceCtxAllocDelegate hwDeviceCtxAlloc,
        AvHwDeviceCtxInitDelegate hwDeviceCtxInit,
        AvBufferRefDelegate bufferRef,
        AvBufferUnrefDelegate bufferUnref,
        AvCodecFlushBuffersDelegate flushCodecBuffers,
        AvSeekFrameDelegate seekFrame)
    {
        this.inputFile = inputFile;
        this.ymmDevicePtr = ymmDevicePtr;
        this.d2dContext = d2dContext;
        this.openInput = openInput;
        this.findStreamInfo = findStreamInfo;
        this.readFrame = readFrame;
        this.closeInput = closeInput;
        this.allocCodecContext = allocCodecContext;
        this.freeCodecContext = freeCodecContext;
        this.parametersToContext = parametersToContext;
        this.openCodec = openCodec;
        this.sendPacket = sendPacket;
        this.receiveFrame = receiveFrame;
        this.packetAlloc = packetAlloc;
        this.packetFree = packetFree;
        this.packetUnref = packetUnref;
        this.frameAlloc = frameAlloc;
        this.frameFree = frameFree;
        this.frameUnref = frameUnref;
        this.frameMoveRef = frameMoveRef;
        this.findHwType = findHwType;
        this.hwDeviceCtxAlloc = hwDeviceCtxAlloc;
        this.hwDeviceCtxInit = hwDeviceCtxInit;
        this.bufferRef = bufferRef;
        this.bufferUnref = bufferUnref;
        this.flushCodecBuffers = flushCodecBuffers;
        this.seekFrame = seekFrame;

        // Vortice ComObject(IntPtr) wraps without calling AddRef; retain an explicit COM reference
        // so disposing FfmpegNativeGpuDecoder does not underflow YMM4's D3D11 device refcount.
        Marshal.AddRef(ymmDevicePtr);
        d3dDevice = new VorticeD3D11Device(ymmDevicePtr);
        d3dContext = d3dDevice.ImmediateContext
            ?? throw new InvalidOperationException("D3D11 ImmediateContext unavailable.");
    }

    public static bool TryCreate(
        string inputFile,
        IntPtr ymmDevicePtr,
        ID2D1DeviceContext6 d2dContext,
        HdrInfo hdrInfo,
        double fps,
        out FfmpegNativeGpuDecoder? decoder)
    {
        decoder = null;
        try
        {
            if (string.IsNullOrWhiteSpace(inputFile) || ymmDevicePtr == IntPtr.Zero)
                return false;

            string root = FfmpegLocator.FindFfmpegDirectory();
            if (!Directory.Exists(root))
                return false;

            EnsureLibrariesLoaded(root);
            if (AvFormatHandle == IntPtr.Zero || AvCodecHandle == IntPtr.Zero || AvUtilHandle == IntPtr.Zero)
                return false;

            if (!TryGetExport<AvFormatOpenInputDelegate>(AvFormatHandle, "avformat_open_input", out var openInput) ||
                !TryGetExport<AvFormatFindStreamInfoDelegate>(AvFormatHandle, "avformat_find_stream_info", out var findStreamInfo) ||
                !TryGetExport<AvFormatReadFrameDelegate>(AvFormatHandle, "av_read_frame", out var readFrame) ||
                !TryGetExport<AvFormatCloseInputDelegate>(AvFormatHandle, "avformat_close_input", out var closeInput) ||
                !TryGetExport<AvSeekFrameDelegate>(AvFormatHandle, "av_seek_frame", out var seekFrame) ||
                !TryGetExport<AvCodecIterateDelegate>(AvCodecHandle, "av_codec_iterate", out var codecIterate) ||
                !TryGetExport<AvCodecIsDecoderDelegate>(AvCodecHandle, "av_codec_is_decoder", out var isDecoder) ||
                !TryGetExport<AvCodecFindDecoderDelegate>(AvCodecHandle, "avcodec_find_decoder", out var findDecoder) ||
                !TryGetExport<AvCodecGetHwConfigDelegate>(AvCodecHandle, "avcodec_get_hw_config", out var getHwConfig) ||
                !TryGetExport<AvCodecAllocContext3Delegate>(AvCodecHandle, "avcodec_alloc_context3", out var allocCodecContext) ||
                !TryGetExport<AvCodecFreeContextDelegate>(AvCodecHandle, "avcodec_free_context", out var freeCodecContext) ||
                !TryGetExport<AvCodecParametersToContextDelegate>(AvCodecHandle, "avcodec_parameters_to_context", out var parametersToContext) ||
                !TryGetExport<AvCodecOpen2Delegate>(AvCodecHandle, "avcodec_open2", out var openCodec) ||
                !TryGetExport<AvCodecSendPacketDelegate>(AvCodecHandle, "avcodec_send_packet", out var sendPacket) ||
                !TryGetExport<AvCodecReceiveFrameDelegate>(AvCodecHandle, "avcodec_receive_frame", out var receiveFrame) ||
                !TryGetExport<AvCodecFlushBuffersDelegate>(AvCodecHandle, "avcodec_flush_buffers", out var flushCodecBuffers) ||
                !TryGetExport<AvPacketAllocDelegate>(AvCodecHandle, "av_packet_alloc", out var packetAlloc) ||
                !TryGetExport<AvPacketFreeDelegate>(AvCodecHandle, "av_packet_free", out var packetFree) ||
                !TryGetExport<AvPacketUnrefDelegate>(AvCodecHandle, "av_packet_unref", out var packetUnref) ||
                !TryGetExport<AvFrameAllocDelegate>(AvUtilHandle, "av_frame_alloc", out var frameAlloc) ||
                !TryGetExport<AvFrameFreeDelegate>(AvUtilHandle, "av_frame_free", out var frameFree) ||
                !TryGetExport<AvFrameUnrefDelegate>(AvUtilHandle, "av_frame_unref", out var frameUnref) ||
                !TryGetExport<AvFrameMoveRefDelegate>(AvUtilHandle, "av_frame_move_ref", out var frameMoveRef) ||
                !TryGetExport<AvHwDeviceFindTypeByNameDelegate>(AvUtilHandle, "av_hwdevice_find_type_by_name", out var findHwType) ||
                !TryGetExport<AvHwDeviceCtxAllocDelegate>(AvUtilHandle, "av_hwdevice_ctx_alloc", out var hwDeviceCtxAlloc) ||
                !TryGetExport<AvHwDeviceCtxInitDelegate>(AvUtilHandle, "av_hwdevice_ctx_init", out var hwDeviceCtxInit) ||
                !TryGetExport<AvBufferRefDelegate>(AvUtilHandle, "av_buffer_ref", out var bufferRef) ||
                !TryGetExport<AvBufferUnrefDelegate>(AvUtilHandle, "av_buffer_unref", out var bufferUnref))
            {
                Debug.WriteLine("[HDRInjector][HDRGPU] Required FFmpeg native exports missing.");
                return false;
            }

            var instance = new FfmpegNativeGpuDecoder(
                inputFile, ymmDevicePtr, d2dContext,
                openInput!, findStreamInfo!, readFrame!, closeInput!,
                allocCodecContext!, freeCodecContext!, parametersToContext!, openCodec!,
                sendPacket!, receiveFrame!, packetAlloc!, packetFree!, packetUnref!,
                frameAlloc!, frameFree!, frameUnref!, frameMoveRef!,
                findHwType!, hwDeviceCtxAlloc!, hwDeviceCtxInit!, bufferRef!, bufferUnref!,
                flushCodecBuffers!, seekFrame!);

            instance.SetFrameRate(fps);
            instance.SetHdrColorInfo(hdrInfo, HdrPreviewManager.GetActiveSdrWhiteNits());

            if (!instance.Initialize(codecIterate!, isDecoder!, findDecoder!, getHwConfig!))
            {
                instance.Dispose();
                return false;
            }

            decoder = instance;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HDRGPU] TryCreate failed: {ex.GetType().Name}: {ex.Message}");
            try { decoder?.Dispose(); } catch { }
            decoder = null;
            return false;
        }
    }

    public void SetFrameRate(double fps)
    {
        if (fps > 0 && double.IsFinite(fps))
            estimatedFrameDurationSec = 1.0 / fps;
    }

    public void SetHdrColorInfo(HdrInfo hdrInfo, float sdrWhiteNits)
    {
        hdrTransferMode = hdrInfo.TransferFunction == HdrTransferFunction.Pq ? 0 : 1;
        hdrColorRange = HdrInjectorSettings.Default.ResolveEffectiveFullRange(hdrInfo) ? 1 : 0;
        hdrColorPrimaries = hdrInfo.ColorPrimaries switch
        {
            HdrColorPrimaries.DisplayP3 => 1,
            HdrColorPrimaries.Bt709 => 2,
            _ => 0,
        };
        hdrSdrWhiteNits = Math.Max(1.0f, sdrWhiteNits);
    }

    public void UpdateColorRange(bool isFullRange)
    {
        int target = isFullRange ? 1 : 0;
        if (hdrColorRange != target)
        {
            hdrColorRange = target;
            InvalidateRingCache();
        }
    }

    public void UpdateSdrWhiteNits(float sdrWhiteNits)
    {
        float clamped = Math.Max(1.0f, sdrWhiteNits);
        if (MathF.Abs(hdrSdrWhiteNits - clamped) > 0.05f)
        {
            hdrSdrWhiteNits = clamped;
            InvalidateRingCache();
        }
    }

    private void InvalidateRingCache()
    {
        ringGeneration++;
        for (int i = 0; i < D2DRingSize; i++)
            d2dRingValid[i] = false;
    }

    private bool Initialize(
        AvCodecIterateDelegate codecIterate,
        AvCodecIsDecoderDelegate isDecoder,
        AvCodecFindDecoderDelegate findDecoder,
        AvCodecGetHwConfigDelegate getHwConfig)
    {
        IntPtr options = IntPtr.Zero;
        inputUrlPtr = Marshal.StringToCoTaskMemUTF8(inputFile);
        if (openInput(ref formatContext, inputUrlPtr, IntPtr.Zero, ref options) < 0 || formatContext == IntPtr.Zero)
            return false;
        if (findStreamInfo(formatContext, IntPtr.Zero) < 0)
            return false;

        int nbStreams = Marshal.ReadInt32(formatContext, OffsetFormatCtxNbStreams);
        IntPtr streamsPtr = Marshal.ReadIntPtr(formatContext, OffsetFormatCtxStreams);
        if (streamsPtr == IntPtr.Zero || nbStreams <= 0)
            return false;

        videoStreamIndex = -1;
        IntPtr selectedStreamPtr = IntPtr.Zero;
        IntPtr selectedCodecPar = IntPtr.Zero;
        int codecId = 0;

        for (int i = 0; i < nbStreams; i++)
        {
            IntPtr st = Marshal.ReadIntPtr(streamsPtr, i * IntPtr.Size);
            if (st == IntPtr.Zero) continue;
            IntPtr cp = Marshal.ReadIntPtr(st, OffsetStreamCodecPar);
            if (cp == IntPtr.Zero) continue;
            int mediaType = Marshal.ReadInt32(cp, OffsetCodecParType);
            if (mediaType == (int)AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                videoStreamIndex = i;
                selectedStreamPtr = st;
                selectedCodecPar = cp;
                codecId = Marshal.ReadInt32(cp, OffsetCodecParId);
                break;
            }
        }

        if (videoStreamIndex < 0 || selectedStreamPtr == IntPtr.Zero || selectedCodecPar == IntPtr.Zero)
            return false;

        for (int i = 0; i < nbStreams; i++)
        {
            if (i == videoStreamIndex)
                continue;

            IntPtr st = Marshal.ReadIntPtr(streamsPtr, i * IntPtr.Size);
            if (st != IntPtr.Zero)
                Marshal.WriteInt32(st, OffsetStreamDiscard, (int)AVDiscard.AVDISCARD_ALL);
        }

        int tbNum = Marshal.ReadInt32(selectedStreamPtr, OffsetStreamTimeBase);
        int tbDen = Marshal.ReadInt32(selectedStreamPtr, OffsetStreamTimeBase + 4);
        if (tbNum > 0 && tbDen > 0)
        {
            timeBaseNum = tbNum;
            timeBaseDen = tbDen;
        }
        streamStartTimePts = Marshal.ReadInt64(selectedStreamPtr, OffsetStreamStartTime);
        formatStartTimeUs = Marshal.ReadInt64(formatContext, OffsetFormatCtxStartTime);

        // Find D3D11VA hardware-capable decoder first (important for AV1 where libdav1d may be default).
        IntPtr hwTypeName = Marshal.StringToCoTaskMemUTF8("d3d11va");
        int hwType;
        try { hwType = findHwType(hwTypeName); }
        finally { Marshal.FreeCoTaskMem(hwTypeName); }
        if (hwType < 0)
            return false;

        IntPtr codec = FindD3D11Decoder(codecId, hwType, codecIterate, isDecoder, findDecoder, getHwConfig);
        if (codec == IntPtr.Zero)
            return false;

        codecContext = allocCodecContext(codec);
        if (codecContext == IntPtr.Zero)
            return false;

        if (parametersToContext(codecContext, selectedCodecPar) < 0)
            return false;

        hwDeviceBufferRef = hwDeviceCtxAlloc(hwType);
        if (hwDeviceBufferRef == IntPtr.Zero)
            return false;

        IntPtr hwDeviceContext = Marshal.ReadIntPtr(hwDeviceBufferRef, IntPtr.Size);
        IntPtr apiHwContext = Marshal.ReadIntPtr(hwDeviceContext, OffsetHwDeviceCtxHwCtx);
        if (apiHwContext == IntPtr.Zero)
            return false;

        IntPtr deviceVtable = Marshal.ReadIntPtr(ymmDevicePtr);
        IntPtr addRefPtr = Marshal.ReadIntPtr(deviceVtable, IntPtr.Size);
        var addRef = Marshal.GetDelegateForFunctionPointer<AddRefDelegate>(addRefPtr);
        addRef(ymmDevicePtr);
        Marshal.WriteIntPtr(apiHwContext, 0, ymmDevicePtr);

        if (hwDeviceCtxInit(hwDeviceBufferRef) < 0)
            return false;

        IntPtr codecHwDeviceBufferRef = bufferRef(hwDeviceBufferRef);
        if (codecHwDeviceBufferRef == IntPtr.Zero)
            return false;

        Marshal.WriteIntPtr(codecContext, OffsetCodecCtxHwDevice, codecHwDeviceBufferRef);

        instanceGetFormatDelegate = (_, pixFmts) =>
        {
            if (pixFmts == IntPtr.Zero) return -1;
            int idx = 0;
            while (true)
            {
                int fmt = Marshal.ReadInt32(pixFmts, idx * 4);
                if (fmt == -1) break;
                if (fmt == hwPixFmt) return fmt;
                idx++;
            }
            return Marshal.ReadInt32(pixFmts);
        };
        Marshal.WriteIntPtr(codecContext, OffsetCodecCtxGetFormat, Marshal.GetFunctionPointerForDelegate(instanceGetFormatDelegate));

        if (openCodec(codecContext, codec, IntPtr.Zero) < 0)
            return false;

        packet = packetAlloc();
        frame = frameAlloc();
        candidateFrame = frameAlloc();
        return packet != IntPtr.Zero && frame != IntPtr.Zero && candidateFrame != IntPtr.Zero;
    }

    private IntPtr FindD3D11Decoder(
        int codecId,
        int hwType,
        AvCodecIterateDelegate codecIterate,
        AvCodecIsDecoderDelegate isDecoder,
        AvCodecFindDecoderDelegate findDecoder,
        AvCodecGetHwConfigDelegate getHwConfig)
    {
        IntPtr opaque = IntPtr.Zero;
        while (true)
        {
            IntPtr c = codecIterate(ref opaque);
            if (c == IntPtr.Zero)
                break;
            if (isDecoder(c) == 0)
                continue;
            int id = Marshal.ReadInt32(c, OffsetCodecId);
            if (id != codecId)
                continue;
            if (SupportsD3D11HwConfig(c, hwType, getHwConfig))
                return c;
        }

        IntPtr fallback = findDecoder(codecId);
        if (fallback != IntPtr.Zero && SupportsD3D11HwConfig(fallback, hwType, getHwConfig))
            return fallback;

        return IntPtr.Zero;
    }

    private bool SupportsD3D11HwConfig(IntPtr codec, int hwType, AvCodecGetHwConfigDelegate getHwConfig)
    {
        for (int i = 0; i < 32; i++)
        {
            IntPtr cfg = getHwConfig(codec, i);
            if (cfg == IntPtr.Zero) break;
            int pixFmt = Marshal.ReadInt32(cfg, OffsetHwConfigPixFmt);
            int methods = Marshal.ReadInt32(cfg, OffsetHwConfigMethods);
            int deviceType = Marshal.ReadInt32(cfg, OffsetHwConfigDeviceType);
            if ((methods & 0x01) != 0 && deviceType == hwType && pixFmt == hwPixFmt)
                return true;
        }
        return false;
    }

    public bool TryGetFrameAtTime(double targetTimeSec, out ID2D1Bitmap1? bitmap, out string failureReason)
    {
        bitmap = null;
        failureReason = string.Empty;

        if (disposed || codecContext == IntPtr.Zero || formatContext == IntPtr.Zero)
        {
            failureReason = "decoder-disposed";
            return false;
        }

        targetTimeSec = Math.Max(0.0, targetTimeSec);
        double halfFrameTol = Math.Clamp(estimatedFrameDurationSec * 0.45, 0.002, 0.025);

        // 1. Check ring buffer PTS cache first (0ms hit for duplicates, pause 1-frame step back, small scrub).
        if (TryFindInRingCache(targetTimeSec, halfFrameTol, out var cachedBitmap))
        {
            bitmap = cachedBitmap;
            lastDeliveredBitmap = cachedBitmap;
            return true;
        }

        // 2. If EOF already reached and target is at/past the last frame, reuse it immediately.
        if (eofReached && !double.IsNaN(eofLastPtsSec) && targetTimeSec >= eofLastPtsSec - halfFrameTol && lastDeliveredBitmap != null)
        {
            bitmap = lastDeliveredBitmap;
            return true;
        }

        // 3. Decide whether to seek or decode forward sequentially.
        double forwardSeekThresholdSec = Math.Max(2.0, estimatedFrameDurationSec * 90.0);
        bool needSeek = false;
        if (!hasDecodedAnyFrame)
        {
            if (targetTimeSec > 0.5)
                needSeek = true;
        }
        else if (targetTimeSec < currentDecodedPtsSec - halfFrameTol)
        {
            needSeek = true;
        }
        else if (targetTimeSec > currentDecodedPtsSec + forwardSeekThresholdSec)
        {
            needSeek = true;
        }

        if (needSeek)
        {
            if (!SeekToTime(targetTimeSec))
            {
                if (lastDeliveredBitmap != null)
                {
                    bitmap = lastDeliveredBitmap;
                    return true;
                }
                failureReason = $"seek-failed t={targetTimeSec:F3}s";
                return false;
            }
        }

        if (DecodeUntilTime(targetTimeSec, halfFrameTol, out var decodedBitmap, out failureReason))
        {
            bitmap = decodedBitmap;
            lastDeliveredBitmap = decodedBitmap;
            return true;
        }

        if (lastDeliveredBitmap != null)
        {
            bitmap = lastDeliveredBitmap;
            return true;
        }

        return false;
    }

    private bool TryFindInRingCache(double targetTimeSec, double halfFrameTol, out ID2D1Bitmap1? bitmap)
    {
        bitmap = null;
        double bestPts = double.NegativeInfinity;
        int bestSlot = -1;
        double minNextPts = double.PositiveInfinity;

        for (int i = 0; i < D2DRingSize; i++)
        {
            if (!d2dRingValid[i] || d2dRingBitmaps[i] == null)
                continue;

            double slotPts = d2dRingPtsSec[i];
            if (Math.Abs(slotPts - targetTimeSec) <= halfFrameTol)
            {
                bitmap = d2dRingBitmaps[i];
                return true;
            }

            if (d2dRingGen[i] != ringGeneration)
                continue;

            if (slotPts <= targetTimeSec && slotPts > bestPts)
            {
                bestPts = slotPts;
                bestSlot = i;
            }
            else if (slotPts > targetTimeSec && slotPts < minNextPts)
            {
                minNextPts = slotPts;
            }
        }

        // Bracketed hit inside same-generation decoded frames (handles long VFR intervals & Pause 1-frame step back).
        if (bestSlot >= 0 && !double.IsPositiveInfinity(minNextPts))
        {
            bitmap = d2dRingBitmaps[bestSlot];
            return true;
        }

        return false;
    }

    private bool SeekToTime(double targetTimeSec)
    {
        const int AVSEEK_FLAG_BACKWARD = 1;

        try
        {
            if (hasPendingPacket)
            {
                packetUnref(packet);
                hasPendingPacket = false;
            }
            frameUnref(frame);
            frameUnref(candidateFrame);
            flushCodecBuffers(codecContext);

            ringGeneration++;
            eofReached = false;
            hasDecodedAnyFrame = false;
            currentDecodedPtsSec = double.NaN;
            prevDecodedPtsSec = double.NaN;

            long basePts = streamStartTimePts != AvNoptsValue ? streamStartTimePts : 0L;
            long streamTs = basePts + (long)Math.Floor(targetTimeSec * timeBaseDen / Math.Max(1, timeBaseNum));
            int rc = seekFrame(formatContext, videoStreamIndex, streamTs, AVSEEK_FLAG_BACKWARD);

            if (rc < 0)
            {
                long baseUs = formatStartTimeUs != AvNoptsValue ? formatStartTimeUs : 0L;
                long tsUs = baseUs + (long)Math.Floor(targetTimeSec * 1_000_000.0);
                rc = seekFrame(formatContext, -1, tsUs, AVSEEK_FLAG_BACKWARD);
            }

            if (rc < 0)
            {
                Debug.WriteLine($"[HDRInjector][HDRGPU] SeekToTime({targetTimeSec:F3}s) failed rc={rc}");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HDRGPU] SeekToTime exception: {ex.Message}");
            return false;
        }
    }

    private bool DecodeUntilTime(double targetTimeSec, double halfFrameTol, out ID2D1Bitmap1? bitmap, out string failureReason)
    {
        bitmap = null;
        failureReason = string.Empty;

        bool draining = false;
        bool hasCandidate = false;
        double candidatePtsSec = double.NaN;
        int totalPacketsRead = 0;
        int videoFramesDecoded = 0;
        const int maxTotalPackets = 20000;
        const int maxVideoFrames = 2000;

        try
        {
            while (totalPacketsRead < maxTotalPackets && videoFramesDecoded < maxVideoFrames)
            {
                // Always try draining decoded frames first.
                int recvRc = receiveFrame(codecContext, frame);
                if (recvRc == 0)
                {
                    int fmt = Marshal.ReadInt32(frame, OffsetFrameFormat);
                    if (fmt != hwPixFmt)
                    {
                        frameUnref(frame);
                        continue;
                    }

                    double ptsSec = ReadFrameTimeSec(frame);
                    if (!double.IsNaN(prevDecodedPtsSec) && ptsSec > prevDecodedPtsSec)
                    {
                        double delta = ptsSec - prevDecodedPtsSec;
                        if (delta is >= 0.004 and <= 0.25)
                            estimatedFrameDurationSec = estimatedFrameDurationSec * 0.7 + delta * 0.3;
                    }
                    prevDecodedPtsSec = ptsSec;
                    currentDecodedPtsSec = ptsSec;
                    hasDecodedAnyFrame = true;
                    videoFramesDecoded++;

                    if (ptsSec + halfFrameTol < targetTimeSec)
                    {
                        // Skip GPU compute conversion for intermediate catch-up frames,
                        // but retain a ref to the latest decoded frame in case EOF follows immediately.
                        frameUnref(candidateFrame);
                        frameMoveRef(candidateFrame, frame);
                        candidatePtsSec = ptsSec;
                        hasCandidate = true;
                        continue;
                    }

                    // Target frame reached: convert ONCE on GPU.
                    if (hasCandidate)
                    {
                        frameUnref(candidateFrame);
                        hasCandidate = false;
                    }

                    bitmap = ConvertFrameToRingBitmap(frame, ptsSec);
                    frameUnref(frame);
                    if (bitmap != null)
                    {
                        if (ptsSec > targetTimeSec + halfFrameTol
                            && TryFindInRingCache(targetTimeSec, halfFrameTol, out var bracketed)
                            && bracketed != null)
                        {
                            bitmap = bracketed;
                        }
                        return true;
                    }

                    failureReason = "gpu-convert-returned-null";
                    return false;
                }

                if (recvRc == AvErrorEagain)
                {
                    if (draining)
                    {
                        eofReached = true;
                        break;
                    }

                    if (hasPendingPacket)
                    {
                        int resendRc = sendPacket(codecContext, packet);
                        if (resendRc == AvErrorEagain)
                            continue;
                        packetUnref(packet);
                        hasPendingPacket = false;
                        continue;
                    }

                    int readRc = readFrame(formatContext, packet);
                    totalPacketsRead++;
                    if (readRc < 0)
                    {
                        // EOF or read error: send NULL packet to flush remaining B-frames.
                        draining = true;
                        sendPacket(codecContext, IntPtr.Zero);
                        continue;
                    }

                    int streamIndex = Marshal.ReadInt32(packet, OffsetPacketStreamIndex);
                    if (streamIndex != videoStreamIndex)
                    {
                        packetUnref(packet);
                        continue;
                    }

                    int sendRc = sendPacket(codecContext, packet);
                    if (sendRc == AvErrorEagain)
                    {
                        hasPendingPacket = true;
                        continue;
                    }

                    packetUnref(packet);
                    continue;
                }

                // AVERROR_EOF or fatal receive error
                eofReached = true;
                break;
            }

            if (hasCandidate)
            {
                bitmap = ConvertFrameToRingBitmap(candidateFrame, candidatePtsSec);
                frameUnref(candidateFrame);
                hasCandidate = false;
                if (bitmap != null)
                {
                    eofLastPtsSec = candidatePtsSec;
                    return true;
                }
            }

            failureReason = eofReached
                ? $"eof-without-frame t={targetTimeSec:F3}s"
                : $"decode-limit-reached pkts={totalPacketsRead} vframes={videoFramesDecoded}";
            return false;
        }
        catch (Exception ex)
        {
            failureReason = $"exception {ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            if (hasCandidate)
                frameUnref(candidateFrame);
            frameUnref(frame);
        }
    }

    private double ReadFrameTimeSec(IntPtr avFrame)
    {
        long pts = Marshal.ReadInt64(avFrame, OffsetFramePts);
        if (pts == AvNoptsValue)
            pts = Marshal.ReadInt64(avFrame, OffsetFrameBestEffortTs);

        if (pts == AvNoptsValue)
            return double.IsNaN(currentDecodedPtsSec) ? 0.0 : currentDecodedPtsSec + estimatedFrameDurationSec;

        long basePts = streamStartTimePts != AvNoptsValue ? streamStartTimePts : 0L;
        double sec = (pts - basePts) * (double)timeBaseNum / Math.Max(1, timeBaseDen);
        return Math.Max(0.0, sec);
    }

    private ID2D1Bitmap1? ConvertFrameToRingBitmap(IntPtr avFrame, double ptsSec)
    {
        IntPtr data0 = Marshal.ReadIntPtr(avFrame, OffsetFrameData);
        IntPtr data1 = Marshal.ReadIntPtr(avFrame, OffsetFrameData + IntPtr.Size);
        if (data0 == IntPtr.Zero)
            return null;

        int width = Marshal.ReadInt32(avFrame, OffsetFrameWidth);
        int height = Marshal.ReadInt32(avFrame, OffsetFrameHeight);
        if (width <= 0 || height <= 0)
            return null;

        int sourceSlice = checked((int)data1.ToInt64());
        // AddRef the borrowed FFmpeg ID3D11Texture2D pointer before wrapping in Vortice ID3D11Texture2D.
        Marshal.AddRef(data0);
        using var source = new VorticeD3D11Texture2D(data0);
        return ConvertP010ToD2DBitmap(source, sourceSlice, width, height, ptsSec);
    }

    private ID2D1Bitmap1? ConvertP010ToD2DBitmap(
        VorticeD3D11Texture2D source,
        int sourceSlice,
        int width,
        int height,
        double ptsSec)
    {
        var device = d3dDevice ?? throw new ObjectDisposedException(nameof(FfmpegNativeGpuDecoder));
        var context = d3dContext ?? throw new ObjectDisposedException(nameof(FfmpegNativeGpuDecoder));

        lock (D3D11ContextLock)
        {
            if (readableP010 is null || readableWidth != width || readableHeight != height)
            {
                readableP010?.Dispose();
                var readableDesc = new Texture2DDescription
                {
                    Width = width,
                    Height = height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.P010,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                };
                readableP010 = device.CreateTexture2D(readableDesc);
                readableWidth = width;
                readableHeight = height;
            }

            var srcDesc = source.Description;
            int copyW = Math.Min(width, srcDesc.Width);
            int copyH = Math.Min(height, srcDesc.Height);
            var srcBox = new Vortice.Mathematics.Box(0, 0, 0, copyW, copyH, 1);
            context.CopySubresourceRegion(readableP010, 0, 0, 0, 0, source, sourceSlice, srcBox);

            EnsurePooledComputeResources(device, width, height);
            EnsureD2DRingBuffer(device, width, height);
            EnsureP010PipelineResources(device);
            UpdateP010PipelineConstants(context);

            int ringSlot = d2dRingIndex;
            d2dRingIndex = (d2dRingIndex + 1) % D2DRingSize;

            var d2dOutput = d2dRingTextures[ringSlot]!;
            var bitmap = d2dRingBitmaps[ringSlot]!;

            context.CSSetShader(p010ToPipelineShader);
            context.CSSetConstantBuffer(0, p010ColorConstants);
            context.CSSetSampler(0, linearSampler);
            context.CSSetShaderResources(0, new[] { pooledYSrv!, pooledUvSrv! });
            context.CSSetUnorderedAccessViews(0, new[] { pooledUav! });
            context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);

            context.CopyResource(d2dOutput, pooledComputeOutput!);

            context.CSSetShaderResources(0, new VorticeD3D11ShaderResourceView[] { null!, null! });
            context.CSSetUnorderedAccessViews(0, new VorticeD3D11UnorderedAccessView[] { null! });
            context.CSSetSamplers(0, new VorticeD3D11SamplerState[] { null! });
            context.CSSetConstantBuffers(0, new VorticeD3D11Buffer[] { null! });
            context.CSSetShader(null);
            context.Flush();

            d2dRingPtsSec[ringSlot] = ptsSec;
            d2dRingGen[ringSlot] = ringGeneration;
            d2dRingValid[ringSlot] = true;
            return bitmap;
        }
    }

    private void EnsurePooledComputeResources(VorticeD3D11Device device, int width, int height)
    {
        if (pooledComputeOutput != null && pooledWidth == width && pooledHeight == height)
            return;

        pooledUav?.Dispose();
        pooledUvSrv?.Dispose();
        pooledYSrv?.Dispose();
        pooledComputeOutput?.Dispose();

        var computeDesc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        pooledComputeOutput = device.CreateTexture2D(computeDesc);

        var ySrvDesc = new ShaderResourceViewDescription
        {
            Format = Format.R16_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 }
        };
        var uvSrvDesc = new ShaderResourceViewDescription
        {
            Format = Format.R16G16_UNorm,
            ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 }
        };
        pooledYSrv = device.CreateShaderResourceView(readableP010!, ySrvDesc);
        pooledUvSrv = device.CreateShaderResourceView(readableP010!, uvSrvDesc);
        pooledUav = device.CreateUnorderedAccessView(pooledComputeOutput);

        pooledWidth = width;
        pooledHeight = height;
    }

    private void EnsureD2DRingBuffer(VorticeD3D11Device device, int width, int height)
    {
        if (d2dRingWidth == width && d2dRingHeight == height && d2dRingTextures[0] != null)
            return;

        for (int i = 0; i < D2DRingSize; i++)
        {
            d2dRingValid[i] = false;
            d2dRingBitmaps[i]?.Dispose();
            d2dRingBitmaps[i] = null;
            d2dRingTextures[i]?.Dispose();
            d2dRingTextures[i] = null;
        }

        var d2dDesc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R16G16B16A16_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.Shared,
        };

        var bitmapProps = new BitmapProperties1(
            new PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied),
            96.0f, 96.0f,
            BitmapOptions.None);

        for (int i = 0; i < D2DRingSize; i++)
        {
            d2dRingTextures[i] = device.CreateTexture2D(d2dDesc);
            using var surface = d2dRingTextures[i]!.QueryInterface<IDXGISurface>();
            d2dRingBitmaps[i] = d2dContext.CreateBitmapFromDxgiSurface(surface, bitmapProps);
        }

        d2dRingWidth = width;
        d2dRingHeight = height;
        d2dRingIndex = 0;
    }

    private void EnsureP010PipelineResources(VorticeD3D11Device device)
    {
        p010ToPipelineShader ??= device.CreateComputeShader(GetP010ShaderBytecode());
        p010ColorConstants ??= device.CreateBuffer(
            16,
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write);
        linearSampler ??= device.CreateSamplerState(new SamplerDescription(
            Vortice.Direct3D11.Filter.MinMagMipLinear,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp));
    }

    private void UpdateP010PipelineConstants(VorticeD3D11DeviceContext context)
    {
        var mapped = context.Map(p010ColorConstants!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            Marshal.WriteInt32(mapped.DataPointer, 0, BitConverter.SingleToInt32Bits(hdrSdrWhiteNits));
            Marshal.WriteInt32(mapped.DataPointer, 4, BitConverter.SingleToInt32Bits((float)hdrTransferMode));
            Marshal.WriteInt32(mapped.DataPointer, 8, BitConverter.SingleToInt32Bits((float)hdrColorRange));
            Marshal.WriteInt32(mapped.DataPointer, 12, BitConverter.SingleToInt32Bits((float)hdrColorPrimaries));
        }
        finally
        {
            context.Unmap(p010ColorConstants!, 0);
        }
    }

    private static byte[] GetP010ShaderBytecode()
    {
        lock (P010ShaderLock)
        {
            if (P010ShaderBytecode != null)
                return P010ShaderBytecode;

            var assembly = Assembly.GetExecutingAssembly();
            using Stream stream = assembly.GetManifestResourceStream("HDRInjector.Shaders.HdrP010ToRgbCS.cso")
                ?? throw new FileNotFoundException("Embedded shader not found: HDRInjector.Shaders.HdrP010ToRgbCS.cso");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            P010ShaderBytecode = ms.ToArray();
            return P010ShaderBytecode;
        }
    }

    private static void EnsureLibrariesLoaded(string root)
    {
        lock (RootLock)
        {
            if (AvFormatHandle != IntPtr.Zero && AvCodecHandle != IntPtr.Zero && AvUtilHandle != IntPtr.Zero)
                return;

            NativeMethods.SetDllDirectory(root);
            foreach (string baseName in new[] { "avutil", "swresample", "swscale", "avcodec", "avformat" })
            {
                string? dll = FindVersionedDll(root, baseName);
                if (dll == null) continue;
                try
                {
                    IntPtr h = NativeLibrary.Load(dll);
                    RootedHandles.Add(h);
                    if (baseName == "avutil") AvUtilHandle = h;
                    else if (baseName == "avcodec") AvCodecHandle = h;
                    else if (baseName == "avformat") AvFormatHandle = h;
                }
                catch { }
            }
        }
    }

    private static string? FindVersionedDll(string root, string baseName)
    {
        string? exact = Directory.GetFiles(root, $"{baseName}-*.dll").FirstOrDefault();
        if (!string.IsNullOrEmpty(exact)) return exact;
        string plain = Path.Combine(root, $"{baseName}.dll");
        return File.Exists(plain) ? plain : null;
    }

    private static bool TryGetExport<T>(IntPtr handle, string name, out T? value) where T : class
    {
        value = null;
        if (handle == IntPtr.Zero || !NativeLibrary.TryGetExport(handle, name, out IntPtr ptr))
            return false;
        value = Marshal.GetDelegateForFunctionPointer(ptr, typeof(T)) as T;
        return value != null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        lastDeliveredBitmap = null;

        try { pooledUav?.Dispose(); } catch { }
        pooledUav = null;
        try { pooledUvSrv?.Dispose(); } catch { }
        pooledUvSrv = null;
        try { pooledYSrv?.Dispose(); } catch { }
        pooledYSrv = null;
        try { pooledComputeOutput?.Dispose(); } catch { }
        pooledComputeOutput = null;
        try { readableP010?.Dispose(); } catch { }
        readableP010 = null;

        for (int i = 0; i < D2DRingSize; i++)
        {
            d2dRingValid[i] = false;
            try { d2dRingBitmaps[i]?.Dispose(); } catch { }
            d2dRingBitmaps[i] = null;
            try { d2dRingTextures[i]?.Dispose(); } catch { }
            d2dRingTextures[i] = null;
        }

        try { linearSampler?.Dispose(); } catch { }
        linearSampler = null;
        try { p010ToPipelineShader?.Dispose(); } catch { }
        p010ToPipelineShader = null;
        try { p010ColorConstants?.Dispose(); } catch { }
        p010ColorConstants = null;
        try { d3dContext?.Dispose(); } catch { }
        d3dContext = null;
        try { d3dDevice?.Dispose(); } catch { }
        d3dDevice = null;

        if (packet != IntPtr.Zero)
        {
            try { packetFree(ref packet); } catch { }
            packet = IntPtr.Zero;
        }
        if (frame != IntPtr.Zero)
        {
            try { frameFree(ref frame); } catch { }
            frame = IntPtr.Zero;
        }
        if (candidateFrame != IntPtr.Zero)
        {
            try { frameFree(ref candidateFrame); } catch { }
            candidateFrame = IntPtr.Zero;
        }
        if (codecContext != IntPtr.Zero)
        {
            try { freeCodecContext(ref codecContext); } catch { }
            codecContext = IntPtr.Zero;
        }
        instanceGetFormatDelegate = null;

        if (hwDeviceBufferRef != IntPtr.Zero)
        {
            try { bufferUnref(ref hwDeviceBufferRef); } catch { }
            hwDeviceBufferRef = IntPtr.Zero;
        }
        if (formatContext != IntPtr.Zero)
        {
            try { closeInput(ref formatContext); } catch { }
            formatContext = IntPtr.Zero;
        }
        if (inputUrlPtr != IntPtr.Zero)
        {
            try { Marshal.FreeCoTaskMem(inputUrlPtr); } catch { }
            inputUrlPtr = IntPtr.Zero;
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool SetDllDirectory(string? lpPathName);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvGetFormatDelegate(IntPtr avctx, IntPtr pixFmts);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatOpenInputDelegate(ref IntPtr ps, IntPtr url, IntPtr fmt, ref IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatFindStreamInfoDelegate(IntPtr ic, IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatReadFrameDelegate(IntPtr s, IntPtr packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvFormatCloseInputDelegate(ref IntPtr ps);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecIterateDelegate(ref IntPtr opaque);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecIsDecoderDelegate(IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecFindDecoderDelegate(int id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecAllocContext3Delegate(IntPtr codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFreeContextDelegate(ref IntPtr avctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecParametersToContextDelegate(IntPtr avctx, IntPtr codecpar);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecOpen2Delegate(IntPtr avctx, IntPtr avCodec, IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecSendPacketDelegate(IntPtr avctx, IntPtr avpkt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvCodecReceiveFrameDelegate(IntPtr avctx, IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvPacketAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketFreeDelegate(ref IntPtr packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvPacketUnrefDelegate(IntPtr packet);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvFrameAllocDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameFreeDelegate(ref IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameUnrefDelegate(IntPtr frame);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvFrameMoveRefDelegate(IntPtr dst, IntPtr src);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvHwDeviceFindTypeByNameDelegate(IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvHwDeviceCtxAllocDelegate(int type);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvBufferRefDelegate(IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvBufferUnrefDelegate(ref IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvHwDeviceCtxInitDelegate(IntPtr bufferRef);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AvCodecGetHwConfigDelegate(IntPtr codec, int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AvCodecFlushBuffersDelegate(IntPtr avctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AvSeekFrameDelegate(IntPtr s, int streamIndex, long timestamp, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint AddRefDelegate(IntPtr self);
}
