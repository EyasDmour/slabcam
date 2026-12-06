using System.Diagnostics;
using System.Globalization;

namespace SlabCam.VirtualCam;

[GeneratedComClass]
public partial class VirtualCamMediaStream
    : IMFAttributes,
        IRawMFMediaStream2,
        IRawMFMediaStream,
        IRawMFMediaEventGenerator,
        IKsControl,
        IDisposable
{
    private const uint NumAllocatorSamples = 16;
    private const uint CreateWaitableTimerManualReset = 0x00000001;
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;

    internal readonly MFAttributes Attributes;
    private readonly Lock _lock = new();
    private readonly VirtualCamMediaSource _source;
    private readonly SharedFrameReader _reader = new();
    private readonly ManualResetEventSlim _stopSignal = new(false);

    private nint _pacingTimer;
    private nint _stopEvent;

    private IComObject<IRawMFMediaEventQueue>? _queue;
    private IComObject<IMFStreamDescriptor>? _descriptor;
    private IComObject<IMFVideoSampleAllocatorEx>? _allocator;
    private IComObject<IMFMediaType>? _mediaType;
    private MF_STREAM_STATE _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
    private bool _allocatorInitialized;

    private Guid _format = Constants.MFVideoFormat_NV12;
    private int _width = 1280;
    private int _height = 720;
    private uint _fpsNum = 30;
    private uint _fpsDen = 1;
    private long _nextFrameTime100Ns;
    private ulong _streamDeliveredSamples;
    private ulong _deliveredSamples;
    private int _statsEndEvents;

    // Telemetry state for 1-second rolling summaries and transition logging.
    private FrameReadStatus _lastReadStatus = FrameReadStatus.FileMissing;
    private int _lastSrcW;
    private int _lastSrcH;
    private long _lastFrameSeq;
    private long _statsWindowStartTick = Stopwatch.GetTimestamp();
    private int _statsDelivered;
    private int _statsLive;
    private int _statsStandby;
    private int _statsDupSeq;
    private int _statsSkippedSeq;
    private double _statsWaitSumMs;
    private double _statsWaitMaxMs;
    private double _statsBlitSumMs;
    private double _statsBlitMaxMs;
    private double _statsTotalMaxMs;
    private double _lastHeartbeatAgeMs;

    public VirtualCamMediaStream(VirtualCamMediaSource source, uint index)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        Attributes = new MFAttributes(nameof(VirtualCamMediaStream));
        SetRequiredStreamAttributes(Attributes.NativeObject, index);

        _queue = RawMfCom.CreateEventQueue();
        _pacingTimer = CreateWaitableTimerExW(
            0,
            0,
            CreateWaitableTimerManualReset | CreateWaitableTimerHighResolution,
            TimerAllAccess
        );
        _stopEvent = CreateEventW(0, bManualReset: true, bInitialState: false, 0);

        (uint W, uint H, uint Fps, Guid Subtype)[] profiles =
        [
            (1280, 720, 30, Constants.MFVideoFormat_NV12),
            (1920, 1080, 30, Constants.MFVideoFormat_NV12),
            (1280, 720, 60, Constants.MFVideoFormat_NV12),
            (1920, 1080, 60, Constants.MFVideoFormat_NV12),
            (640, 480, 30, Constants.MFVideoFormat_NV12),
            (1280, 720, 30, Constants.MFVideoFormat_RGB32),
            (1920, 1080, 30, Constants.MFVideoFormat_RGB32),
            (640, 480, 30, Constants.MFVideoFormat_RGB32),
        ];

        var mediaTypes = new IMFMediaType[profiles.Length];
        for (int i = 0; i < profiles.Length; i++)
            mediaTypes[i] = CreateVideoMediaType(
                profiles[i].W,
                profiles[i].H,
                profiles[i].Fps,
                profiles[i].Subtype
            );

        Functions
            .MFCreateStreamDescriptor(
                index,
                (uint)mediaTypes.Length,
                mediaTypes,
                out var descriptor
            )
            .ThrowOnError();
        SetRequiredStreamAttributes(descriptor, index);

        descriptor.GetMediaTypeHandler(out var handlerObj).ThrowOnError();
        using var handler = new ComObject<IMFMediaTypeHandler>(handlerObj);
        handler.Object.SetCurrentMediaType(mediaTypes[0]).ThrowOnError();

        _descriptor = new ComObject<IMFStreamDescriptor>(descriptor);
        mediaTypes.Dispose();
        DiagLog.Info(
            "MediaStream",
            $"ctor(index={index}) advertised {profiles.Length} media types (default 1280x720@30 NV12)"
        );
    }

    private static void SetRequiredStreamAttributes(IMFAttributes target, uint streamId)
    {
        target
            .SetGUID(Constants.MF_DEVICESTREAM_STREAM_CATEGORY, Constants.PINNAME_VIDEO_CAPTURE)
            .ThrowOnError();
        target.SetUINT32(Constants.MF_DEVICESTREAM_STREAM_ID, streamId).ThrowOnError();
        target.SetUINT32(Constants.MF_DEVICESTREAM_FRAMESERVER_SHARED, 1u).ThrowOnError();
        target
            .SetUINT32(
                Constants.MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES,
                (uint)MFFrameSourceTypes.MFFrameSourceTypes_Color
            )
            .ThrowOnError();
    }

    private static IMFMediaType CreateVideoMediaType(
        uint width,
        uint height,
        uint fps,
        Guid subtype
    )
    {
        Functions.MFCreateMediaType(out var type).ThrowOnError();
        bool isNv12 = subtype == Constants.MFVideoFormat_NV12;
        uint stride = isNv12 ? width : width * 4u;
        uint sampleSize = isNv12 ? (width * height * 3u / 2u) : (width * height * 4u);
        uint bitrate = (uint)Math.Min(uint.MaxValue, (ulong)sampleSize * 8UL * fps);

        type.SetGUID(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video).ThrowOnError();
        type.SetGUID(Constants.MF_MT_SUBTYPE, subtype).ThrowOnError();
        type.SetSize(Constants.MF_MT_FRAME_SIZE, width, height);
        type.SetUINT32(Constants.MF_MT_DEFAULT_STRIDE, stride).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_SAMPLE_SIZE, sampleSize).ThrowOnError();
        type.SetUINT32(Constants.MF_MT_FIXED_SIZE_SAMPLES, 1u).ThrowOnError();
        type.SetUINT32(
                Constants.MF_MT_INTERLACE_MODE,
                (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive
            )
            .ThrowOnError();
        type.SetUINT32(Constants.MF_MT_ALL_SAMPLES_INDEPENDENT, 1u).ThrowOnError();
        type.SetRatio(Constants.MF_MT_FRAME_RATE, fps, 1u);
        type.SetRatio(Constants.MF_MT_PIXEL_ASPECT_RATIO, 1u, 1u);
        type.SetUINT32(Constants.MF_MT_AVG_BITRATE, bitrate).ThrowOnError();
        return type;
    }

    public static MFSampleAllocatorUsage GetAllocatorUsage() =>
        MFSampleAllocatorUsage.MFSampleAllocatorUsage_UsesProvidedAllocator;

    internal IComObject<IMFStreamDescriptor>? StreamDescriptor => _descriptor;

    internal bool TryGetStreamId(out uint id)
    {
        lock (_lock)
        {
            if (_descriptor is null)
            {
                id = 0;
                return false;
            }
            return !_descriptor.Object.GetStreamIdentifier(out id).IsError;
        }
    }

    public HRESULT SetAllocator(nint allocator)
    {
        if (allocator == 0)
            return Constants.E_POINTER;

        lock (_lock)
        {
            if (_allocatorInitialized && _allocator is not null)
            {
                _ = _allocator.Object.UninitializeSampleAllocator();
                _allocatorInitialized = false;
            }

            _allocator?.Dispose();
            _allocator = RawMfCom.WrapBorrowed<IMFVideoSampleAllocatorEx>(allocator);
            return _allocator is null ? Constants.E_NOINTERFACE : Constants.S_OK;
        }
    }

    public HRESULT Start(IMFMediaType? type, bool sendEvent = true)
    {
        lock (_lock)
        {
            if (_queue is null || _allocator is null)
            {
                DiagLog.Warn(
                    "MediaStream",
                    $"Start -> MF_E_SHUTDOWN (queue={_queue != null} allocator={_allocator != null})"
                );
                return Constants.MF_E_SHUTDOWN;
            }

            if (type is not null)
            {
                Interlocked
                    .Exchange(ref _mediaType, RawMfCom.AddRefClone<IMFMediaType>(type))
                    ?.Dispose();

                type.GetGUID(Constants.MF_MT_SUBTYPE, out _format).ThrowOnError();
                if (
                    type.TryGetSize(Constants.MF_MT_FRAME_SIZE, out uint w, out uint h)
                    && w > 0
                    && h > 0
                )
                {
                    _width = (int)w;
                    _height = (int)h;
                }
                if (
                    type.TryGetRatio(Constants.MF_MT_FRAME_RATE, out uint num, out uint den)
                    && num > 0
                    && den > 0
                )
                {
                    _fpsNum = num;
                    _fpsDen = den;
                }
            }

            if (!_allocatorInitialized || type is not null)
            {
                if (_allocatorInitialized)
                {
                    _ = _allocator.Object.UninitializeSampleAllocator();
                    _allocatorInitialized = false;
                }

                if (_mediaType is null)
                {
                    DiagLog.Error(
                        "MediaStream",
                        "Start called with no negotiated media type -> MF_E_NOT_INITIALIZED"
                    );
                    return Constants.MF_E_NOT_INITIALIZED;
                }

                HRESULT hrAlloc = _allocator.Object.InitializeSampleAllocator(
                    NumAllocatorSamples,
                    _mediaType.Object
                );
                if (hrAlloc.IsError)
                {
                    DiagLog.Error(
                        "MediaStream",
                        $"InitializeSampleAllocator({NumAllocatorSamples}) failed hr=0x{hrAlloc.Value:X8}"
                    );
                    return hrAlloc;
                }
                _allocatorInitialized = true;
            }

            string fmtName =
                _format == Constants.MFVideoFormat_NV12 ? "NV12"
                : _format == Constants.MFVideoFormat_RGB32 ? "RGB32"
                : _format.ToString("B");
            DiagLog.Info(
                "MediaStream",
                $"Start(type={type != null} sendEvent={sendEvent}) format={fmtName} {_width}x{_height} @{_fpsNum}/{_fpsDen}fps allocatorSamples={NumAllocatorSamples}"
            );

            ResetStopSignal();
            _nextFrameTime100Ns = 0;
            _streamDeliveredSamples = 0;
            _statsWindowStartTick = Stopwatch.GetTimestamp();
            if (sendEvent)
                _queue
                    .Object.QueueEventParamVar(
                        (uint)MF_EVENT_TYPE.MEStreamStarted,
                        Guid.Empty,
                        Constants.S_OK,
                        0
                    )
                    .ThrowOnError();
            _state = MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;
            return Constants.S_OK;
        }
    }

    public HRESULT Stop(bool sendEvent = true)
    {
        DiagLog.Info(
            "MediaStream",
            $"Stop(sendEvent={sendEvent}) streamSamples={_streamDeliveredSamples} totalSamples={_deliveredSamples}"
        );
        SignalStop();
        lock (_lock)
        {
            if (_queue is null)
                return Constants.MF_E_SHUTDOWN;

            if (_allocatorInitialized && _allocator is not null)
            {
                _ = _allocator.Object.UninitializeSampleAllocator();
                _allocatorInitialized = false;
            }

            if (sendEvent && _state != MF_STREAM_STATE.MF_STREAM_STATE_STOPPED)
                _ = _queue.Object.QueueEventParamVar(
                    (uint)MF_EVENT_TYPE.MEStreamStopped,
                    Guid.Empty,
                    Constants.S_OK,
                    0
                );

            _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            return Constants.S_OK;
        }
    }

    public void Shutdown()
    {
        DiagLog.Info(
            "MediaStream",
            $"Shutdown() streamSamples={_streamDeliveredSamples} totalSamples={_deliveredSamples}"
        );
        SignalStop();
        lock (_lock)
        {
            if (_allocatorInitialized && _allocator is not null)
            {
                _ = _allocator.Object.UninitializeSampleAllocator();
                _allocatorInitialized = false;
            }
            if (_queue is not null)
            {
                _ = _queue.Object.Shutdown();
                _queue.Dispose();
                _queue = null;
            }
            Interlocked.Exchange(ref _mediaType, null)?.Dispose();
            _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
        }
    }

    public HRESULT BeginGetEvent(nint callback, nint state)
    {
        lock (_lock)
        {
            return _queue is null
                ? Constants.MF_E_SHUTDOWN
                : _queue.Object.BeginGetEvent(callback, state);
        }
    }

    public HRESULT EndGetEvent(nint result, out nint evt)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                evt = 0;
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.EndGetEvent(result, out evt);
            if (!hr.IsError)
                Interlocked.Increment(ref _statsEndEvents);
            return hr;
        }
    }

    public HRESULT GetEvent(MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS flags, out nint evt)
    {
        IComObject<IRawMFMediaEventQueue>? queue;
        lock (_lock)
        {
            queue = _queue;
        }
        if (queue is null)
        {
            evt = 0;
            return Constants.MF_E_SHUTDOWN;
        }
        return queue.Object.GetEvent((uint)flags, out evt);
    }

    public HRESULT QueueEvent(uint type, in Guid extendedType, int hrStatus, nint value)
    {
        lock (_lock)
        {
            return _queue is null
                ? Constants.MF_E_SHUTDOWN
                : _queue.Object.QueueEventParamVar(type, extendedType, hrStatus, value);
        }
    }

    public HRESULT GetMediaSource(out nint mediaSource)
    {
        mediaSource = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(
            _source,
            typeof(IRawMFMediaSource).GUID
        );
        return mediaSource != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
    }

    public HRESULT GetStreamDescriptor(out nint streamDescriptor)
    {
        lock (_lock)
        {
            if (_descriptor is null)
            {
                streamDescriptor = 0;
                return Constants.MF_E_SHUTDOWN;
            }
            streamDescriptor =
                DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFStreamDescriptor>(
                    _descriptor
                );
            return streamDescriptor != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
        }
    }

    public HRESULT GetStreamState(out MF_STREAM_STATE value)
    {
        lock (_lock)
        {
            value = _state;
            return Constants.S_OK;
        }
    }

    public HRESULT SetStreamState(MF_STREAM_STATE value)
    {
        lock (_lock)
        {
            DiagLog.Info("MediaStream", $"SetStreamState({_state} -> {value})");
            if (_state == value)
                return Constants.S_OK;

            return value switch
            {
                MF_STREAM_STATE.MF_STREAM_STATE_STOPPED => Stop(sendEvent: false),
                MF_STREAM_STATE.MF_STREAM_STATE_RUNNING => Start(null, sendEvent: false),
                MF_STREAM_STATE.MF_STREAM_STATE_PAUSED
                    when _state == MF_STREAM_STATE.MF_STREAM_STATE_RUNNING => SetPaused(),
                _ => Constants.MF_E_INVALID_STATE_TRANSITION,
            };
        }

        HRESULT SetPaused()
        {
            _state = MF_STREAM_STATE.MF_STREAM_STATE_PAUSED;
            return Constants.S_OK;
        }
    }

    public unsafe HRESULT RequestSample(nint token)
    {
        long t0 = Stopwatch.GetTimestamp();
        long frameDuration = 10_000_000L * _fpsDen / Math.Max(1u, _fpsNum);
        long now = Functions.MFGetSystemTime();
        double waitMs = 0;
        if (_nextFrameTime100Ns > now)
        {
            long remaining100Ns = Math.Min(1_000_000L, _nextFrameTime100Ns - now);
            if (remaining100Ns >= 5_000L)
            {
                long waitStart = Stopwatch.GetTimestamp();
                WaitPacing(remaining100Ns);
                waitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            }
        }

        try
        {
            lock (_lock)
            {
                if (_queue is null || _allocator is null)
                {
                    DiagLog.Warn("MediaStream", "RequestSample -> MF_E_SHUTDOWN");
                    return Constants.MF_E_SHUTDOWN;
                }

                if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                {
                    DiagLog.Warn(
                        "MediaStream",
                        $"RequestSample while state={_state} -> MF_E_INVALIDREQUEST"
                    );
                    return Constants.MF_E_INVALIDREQUEST;
                }

                HRESULT hrAlloc = _allocator.Object.AllocateSample(out var sampleRaw);
                if (hrAlloc == Constants.MF_E_SAMPLEALLOCATOR_EMPTY)
                {
                    DiagLog.Warn(
                        "MediaStream",
                        $"AllocateSample returned MF_E_SAMPLEALLOCATOR_EMPTY at streamSample=#{_streamDeliveredSamples}; forcing GC and retrying once"
                    );
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    hrAlloc = _allocator.Object.AllocateSample(out sampleRaw);
                }

                if (hrAlloc.IsError)
                {
                    DiagLog.Error(
                        "MediaStream",
                        $"AllocateSample failed hr=0x{hrAlloc.Value:X8} streamSamples={_streamDeliveredSamples} totalSamples={_deliveredSamples}"
                    );
                    return hrAlloc;
                }

                bool isNv12 = _format == Constants.MFVideoFormat_NV12;
                FrameReadResult readResult;
                bool used2D;
                int pitch;
                uint bufLen;
                double blitMs;
                nint sampleRefProbe = 0;

                {
                    using var sample = new ComObject<IMFSample>(sampleRaw);
                    sample.Object.GetBufferByIndex(0, out var bufferRaw).ThrowOnError();
                    using var buffer = new ComObject<IMFMediaBuffer>(bufferRaw);

                    long blitStart = Stopwatch.GetTimestamp();
                    readResult = FillBuffer(
                        buffer,
                        _width,
                        _height,
                        isNv12,
                        out used2D,
                        out pitch,
                        out bufLen
                    );
                    blitMs = Stopwatch.GetElapsedTime(blitStart).TotalMilliseconds;

                    long sampleTime = Functions.MFGetSystemTime();
                    if (
                        _nextFrameTime100Ns == 0
                        || sampleTime - _nextFrameTime100Ns > frameDuration * 2
                    )
                        _nextFrameTime100Ns = sampleTime + frameDuration;
                    else
                        _nextFrameTime100Ns += frameDuration;

                    sample.Object.SetSampleTime(sampleTime).ThrowOnError();
                    sample.Object.SetSampleDuration(frameDuration).ThrowOnError();

                    if (token != 0)
                        sample
                            .Object.SetUnknown(Constants.MFSampleExtension_Token, token)
                            .ThrowOnError();

                    DirectN.Extensions.Com.ComObject.WithComInstance(sample, unk =>
                    {
                        _queue
                            .Object.QueueEventParamUnk(
                                (uint)MF_EVENT_TYPE.MEMediaSample,
                                Guid.Empty,
                                Constants.S_OK,
                                unk
                            )
                            .ThrowOnError();
                    });

                    if (_streamDeliveredSamples < 5)
                        sampleRefProbe = DirectN.Extensions.Com.ComObject.ToComInstance(sample);
                }

                int sampleRefsAfterDispose =
                    sampleRefProbe != 0 ? Marshal.Release(sampleRefProbe) : -1;

                _streamDeliveredSamples++;
                _deliveredSamples++;
                double totalMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

                RecordTelemetry(
                    readResult,
                    used2D,
                    pitch,
                    bufLen,
                    isNv12,
                    waitMs,
                    blitMs,
                    totalMs,
                    token,
                    sampleRefsAfterDispose
                );

                return Constants.S_OK;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Error(
                "MediaStream",
                $"RequestSample threw exception at streamSample=#{_streamDeliveredSamples} total=#{_deliveredSamples}",
                ex
            );
            return ex.HResult;
        }
    }

    private void RecordTelemetry(
        FrameReadResult read,
        bool used2D,
        int pitch,
        uint bufLen,
        bool isNv12,
        double waitMs,
        double blitMs,
        double totalMs,
        nint token,
        int sampleRefsAfterDispose
    )
    {
        if (_streamDeliveredSamples <= 5)
        {
            DiagLog.Info(
                "MediaStream",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Sample #{_streamDeliveredSamples} (total={_deliveredSamples}): status={read.Status} src={read.SrcWidth}x{read.SrcHeight} dst={_width}x{_height}({(isNv12 ? "NV12" : "RGB32")}) "
                        + $"lock={(used2D ? "2D" : "1D")} pitch={pitch} bufLen={bufLen} seq={read.FrameSeq} hbAge={read.HeartbeatAgeMs:F1}ms "
                        + $"wait={waitMs:F1}ms blit={blitMs:F2}ms total={totalMs:F1}ms refs={sampleRefsAfterDispose} token=0x{token:X}"
                )
            );
        }

        if (read.Status != _lastReadStatus)
        {
            DiagLog.Info(
                "MediaStream",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ReadStatus transition: {_lastReadStatus} -> {read.Status} (state={read.HeaderState} hbAge={read.HeartbeatAgeMs:F1}ms seq={read.FrameSeq} detail={read.Detail ?? "-"})"
                )
            );
            _lastReadStatus = read.Status;
        }

        if (read.IsOk && (read.SrcWidth != _lastSrcW || read.SrcHeight != _lastSrcH))
        {
            DiagLog.Info(
                "MediaStream",
                $"Source resolution changed: {_lastSrcW}x{_lastSrcH} -> {read.SrcWidth}x{read.SrcHeight} (dst={_width}x{_height})"
            );
            _lastSrcW = read.SrcWidth;
            _lastSrcH = read.SrcHeight;
        }

        if (totalMs > 55.0)
        {
            DiagLog.Warn(
                "MediaStream",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Slow RequestSample #{_deliveredSamples}: total={totalMs:F1}ms wait={waitMs:F1}ms blit={blitMs:F2}ms status={read.Status}"
                )
            );
        }

        _statsDelivered++;
        if (read.IsOk)
        {
            _statsLive++;
            if (_lastFrameSeq > 0)
            {
                if (read.FrameSeq == _lastFrameSeq)
                    _statsDupSeq++;
                else if (read.FrameSeq > _lastFrameSeq + 1)
                    _statsSkippedSeq += (int)(read.FrameSeq - _lastFrameSeq - 1);
            }
            _lastFrameSeq = read.FrameSeq;
            _lastHeartbeatAgeMs = read.HeartbeatAgeMs;
        }
        else
        {
            _statsStandby++;
        }

        _statsWaitSumMs += waitMs;
        if (waitMs > _statsWaitMaxMs)
            _statsWaitMaxMs = waitMs;
        _statsBlitSumMs += blitMs;
        if (blitMs > _statsBlitMaxMs)
            _statsBlitMaxMs = blitMs;
        if (totalMs > _statsTotalMaxMs)
            _statsTotalMaxMs = totalMs;

        double elapsedSec = Stopwatch.GetElapsedTime(_statsWindowStartTick).TotalSeconds;
        if (elapsedSec >= 1.0)
        {
            double avgWait = _statsDelivered > 0 ? _statsWaitSumMs / _statsDelivered : 0;
            double avgBlit = _statsDelivered > 0 ? _statsBlitSumMs / _statsDelivered : 0;
            int endEvents = Interlocked.Exchange(ref _statsEndEvents, 0);
            DiagLog.Info(
                "MediaStream",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"STATS 1s: delivered={_statsDelivered} ({_statsDelivered / elapsedSec:F1}fps) endEvt={endEvents} live={_statsLive} standby={_statsStandby} "
                        + $"dupSeq={_statsDupSeq} skippedSeq={_statsSkippedSeq} avgWait={avgWait:F1}ms maxWait={_statsWaitMaxMs:F1}ms "
                        + $"avgBlit={avgBlit:F2}ms maxBlit={_statsBlitMaxMs:F2}ms maxTotal={_statsTotalMaxMs:F1}ms "
                        + $"seq={_lastFrameSeq} src={_lastSrcW}x{_lastSrcH} dst={_width}x{_height}({(isNv12 ? "NV12" : "RGB32")}) hbAge={_lastHeartbeatAgeMs:F0}ms"
                )
            );

            _statsWindowStartTick = Stopwatch.GetTimestamp();
            _statsDelivered = 0;
            _statsLive = 0;
            _statsStandby = 0;
            _statsDupSeq = 0;
            _statsSkippedSeq = 0;
            _statsWaitSumMs = 0;
            _statsWaitMaxMs = 0;
            _statsBlitSumMs = 0;
            _statsBlitMaxMs = 0;
            _statsTotalMaxMs = 0;
        }
    }

    private unsafe FrameReadResult FillBuffer(
        IComObject<IMFMediaBuffer> buffer,
        int width,
        int height,
        bool isNv12,
        out bool used2D,
        out int pitch,
        out uint bufLen
    )
    {
        using var buffer2D = buffer.As<IMF2DBuffer2>();
        if (buffer2D is not null)
        {
            used2D = true;
            buffer2D
                .Object.Lock2DSize(
                    MF2DBuffer_LockFlags.MF2DBuffer_LockFlags_Write,
                    out nint scanline0,
                    out pitch,
                    out _,
                    out bufLen
                )
                .ThrowOnError();
            try
            {
                return WriteFrameBytes((byte*)scanline0, pitch, width, height, isNv12);
            }
            finally
            {
                _ = buffer2D.Object.Unlock2D();
            }
        }

        used2D = false;
        int linearPitch = isNv12 ? width : width * 4;
        pitch = linearPitch;
        bufLen = (uint)(isNv12 ? width * height * 3 / 2 : width * height * 4);
        FrameReadResult result = default;
        buffer.WithLock(
            (ptr, _, _) => result = WriteFrameBytes((byte*)ptr, linearPitch, width, height, isNv12)
        );
        buffer.SetCurrentLength(bufLen);
        return result;
    }

    private unsafe FrameReadResult WriteFrameBytes(
        byte* dst,
        int pitch,
        int width,
        int height,
        bool isNv12
    )
    {
        FrameReadResult res = _reader.TryBlitLatestFrame(dst, pitch, width, height, isNv12);
        if (res.IsOk)
            return res;

        if (isNv12)
            VirtualCamFrameBlitter.WriteStandbyNv12(dst, pitch, width, height);
        else
            VirtualCamFrameBlitter.WriteStandbyRgb32(dst, pitch, width, height);

        return res;
    }

    public HRESULT KsProperty(
        in KSIDENTIFIER Property,
        uint PropertyLength,
        nint PropertyData,
        uint DataLength,
        out uint BytesReturned
    )
    {
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT KsMethod(
        in KSIDENTIFIER Method,
        uint MethodLength,
        nint MethodData,
        uint DataLength,
        out uint BytesReturned
    )
    {
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    public HRESULT KsEvent(
        in KSIDENTIFIER Event,
        uint EventLength,
        nint EventData,
        uint DataLength,
        out uint BytesReturned
    )
    {
        BytesReturned = 0;
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    private void ResetStopSignal()
    {
        _stopSignal.Reset();
        if (_stopEvent != 0)
            _ = ResetEvent(_stopEvent);
    }

    private void SignalStop()
    {
        _stopSignal.Set();
        if (_stopEvent != 0)
            _ = SetEvent(_stopEvent);
    }

    private unsafe void WaitPacing(long remaining100Ns)
    {
        nint timer = _pacingTimer;
        nint stopEvt = _stopEvent;
        if (timer != 0 && stopEvt != 0)
        {
            long dueTime = -remaining100Ns;
            if (SetWaitableTimer(timer, ref dueTime, 0, 0, 0, false))
            {
                nint* handles = stackalloc nint[2];
                handles[0] = stopEvt;
                handles[1] = timer;
                _ = WaitForMultipleObjects(2, handles, false, 150);
                return;
            }
        }

        _stopSignal.Wait((int)Math.Max(1, remaining100Ns / 10_000));
    }

    public void Dispose()
    {
        Shutdown();
        _reader.Dispose();
        _stopSignal.Dispose();
        nint timer = Interlocked.Exchange(ref _pacingTimer, 0);
        if (timer != 0)
            _ = CloseHandle(timer);
        nint stopEvt = Interlocked.Exchange(ref _stopEvent, 0);
        if (stopEvt != 0)
            _ = CloseHandle(stopEvt);
        Attributes.Dispose();
        Interlocked.Exchange(ref _mediaType, null)?.Dispose();
        Interlocked.Exchange(ref _descriptor, null)?.Dispose();
        Interlocked.Exchange(ref _allocator, null)?.Dispose();
        GC.SuppressFinalize(this);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(
        nint lpTimerAttributes,
        nint lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(
        nint hTimer,
        ref long lpDueTime,
        int lPeriod,
        nint pfnCompletionRoutine,
        nint lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateEventW(
        nint lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        nint lpName
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ResetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint WaitForMultipleObjects(
        uint nCount,
        nint* lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    HRESULT IMFAttributes.Compare(
        IMFAttributes? pTheirs,
        MF_ATTRIBUTES_MATCH_TYPE MatchType,
        out BOOL pbResult
    ) => ((IMFAttributes)Attributes).Compare(pTheirs, MatchType, out pbResult);

    HRESULT IMFAttributes.CompareItem(in Guid guidKey, in PROPVARIANT Value, out BOOL pbResult) =>
        ((IMFAttributes)Attributes).CompareItem(guidKey, Value, out pbResult);

    HRESULT IMFAttributes.CopyAllItems(IMFAttributes? pDest) =>
        ((IMFAttributes)Attributes).CopyAllItems(pDest);

    HRESULT IMFAttributes.DeleteAllItems() => ((IMFAttributes)Attributes).DeleteAllItems();

    HRESULT IMFAttributes.DeleteItem(in Guid guidKey) =>
        ((IMFAttributes)Attributes).DeleteItem(guidKey);

    HRESULT IMFAttributes.GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize) =>
        ((IMFAttributes)Attributes).GetAllocatedBlob(guidKey, out ppBuf, out pcbSize);

    HRESULT IMFAttributes.GetAllocatedString(
        in Guid guidKey,
        out PWSTR ppwszValue,
        out uint pcchLength
    ) => ((IMFAttributes)Attributes).GetAllocatedString(guidKey, out ppwszValue, out pcchLength);

    HRESULT IMFAttributes.GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize) =>
        ((IMFAttributes)Attributes).GetBlob(guidKey, pBuf, cbBufSize, pcbBlobSize);

    HRESULT IMFAttributes.GetBlobSize(in Guid guidKey, out uint pcbBlobSize) =>
        ((IMFAttributes)Attributes).GetBlobSize(guidKey, out pcbBlobSize);

    HRESULT IMFAttributes.GetCount(out uint pcItems) =>
        ((IMFAttributes)Attributes).GetCount(out pcItems);

    HRESULT IMFAttributes.GetDouble(in Guid guidKey, out double pfValue) =>
        ((IMFAttributes)Attributes).GetDouble(guidKey, out pfValue);

    HRESULT IMFAttributes.GetGUID(in Guid guidKey, out Guid pguidValue) =>
        ((IMFAttributes)Attributes).GetGUID(guidKey, out pguidValue);

    HRESULT IMFAttributes.GetItem(in Guid guidKey, nint pValue) =>
        ((IMFAttributes)Attributes).GetItem(guidKey, pValue);

    HRESULT IMFAttributes.GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue) =>
        ((IMFAttributes)Attributes).GetItemByIndex(unIndex, out pguidKey, pValue);

    HRESULT IMFAttributes.GetItemType(in Guid guidKey, out MF_ATTRIBUTE_TYPE pType) =>
        ((IMFAttributes)Attributes).GetItemType(guidKey, out pType);

    HRESULT IMFAttributes.GetString(
        in Guid guidKey,
        PWSTR pwszValue,
        uint cchBufSize,
        nint pcchLength
    ) => ((IMFAttributes)Attributes).GetString(guidKey, pwszValue, cchBufSize, pcchLength);

    HRESULT IMFAttributes.GetStringLength(in Guid guidKey, out uint pcchLength) =>
        ((IMFAttributes)Attributes).GetStringLength(guidKey, out pcchLength);

    HRESULT IMFAttributes.GetUINT32(in Guid guidKey, out uint punValue) =>
        ((IMFAttributes)Attributes).GetUINT32(guidKey, out punValue);

    HRESULT IMFAttributes.GetUINT64(in Guid guidKey, out ulong punValue) =>
        ((IMFAttributes)Attributes).GetUINT64(guidKey, out punValue);

    HRESULT IMFAttributes.GetUnknown(in Guid guidKey, in Guid riid, out nint ppv) =>
        ((IMFAttributes)Attributes).GetUnknown(guidKey, riid, out ppv);

    HRESULT IMFAttributes.LockStore() => ((IMFAttributes)Attributes).LockStore();

    HRESULT IMFAttributes.SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize) =>
        ((IMFAttributes)Attributes).SetBlob(guidKey, pBuf, cbBufSize);

    HRESULT IMFAttributes.SetDouble(in Guid guidKey, double fValue) =>
        ((IMFAttributes)Attributes).SetDouble(guidKey, fValue);

    HRESULT IMFAttributes.SetGUID(in Guid guidKey, in Guid guidValue) =>
        ((IMFAttributes)Attributes).SetGUID(guidKey, guidValue);

    HRESULT IMFAttributes.SetItem(in Guid guidKey, in PROPVARIANT Value) =>
        ((IMFAttributes)Attributes).SetItem(guidKey, Value);

    HRESULT IMFAttributes.SetString(in Guid guidKey, PWSTR wszValue) =>
        ((IMFAttributes)Attributes).SetString(guidKey, wszValue);

    HRESULT IMFAttributes.SetUINT32(in Guid guidKey, uint unValue) =>
        ((IMFAttributes)Attributes).SetUINT32(guidKey, unValue);

    HRESULT IMFAttributes.SetUINT64(in Guid guidKey, ulong unValue) =>
        ((IMFAttributes)Attributes).SetUINT64(guidKey, unValue);

    HRESULT IMFAttributes.SetUnknown(in Guid guidKey, nint pUnknown) =>
        ((IMFAttributes)Attributes).SetUnknown(guidKey, pUnknown);

    HRESULT IMFAttributes.UnlockStore() => ((IMFAttributes)Attributes).UnlockStore();
}
