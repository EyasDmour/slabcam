using System.Collections.Concurrent;

namespace SlabCam.VirtualCam;

[GeneratedComClass]
public sealed partial class VirtualCamMediaSource
    : MfAttributesBase,
        IRawMFMediaSourceEx,
        IRawMFMediaSource,
        IRawMFMediaEventGenerator,
        IMFSampleAllocatorControl,
        IMFGetService,
        IKsControl,
        IDisposable
{
    private readonly Lock _lock = new();
    private readonly VirtualCamMediaStream[] _streams;
    private readonly ConcurrentDictionary<string, int> _seenKsKeys = new();
    private IComObject<IRawMFMediaEventQueue>? _queue;
    private ComObject<IMFPresentationDescriptor>? _presentationDescriptor;

    public VirtualCamMediaSource()
        : base(nameof(VirtualCamMediaSource))
    {
        DiagLog.Info("MediaSource", "ctor() initializing...");
        _streams = [new VirtualCamMediaStream(this, 0)];

        // Advertise both standard (<=30 fps) and high-frame-rate (>=60 fps) sensor profiles so
        // Windows Frame Server selects the right media type range cleanly.
        uint streamId = 0;
        Functions
            .MFCreateSensorProfile(Constants.KSCAMERAPROFILE_Legacy, 0, PWSTR.Null, out var legacy)
            .ThrowOnError();
        legacy.AddProfileFilter(streamId, PWSTR.From("((RES==;FRT<=30,1;SUT==))")).ThrowOnError();

        Functions
            .MFCreateSensorProfile(
                Constants.KSCAMERAPROFILE_HighFrameRate,
                0,
                PWSTR.Null,
                out var high
            )
            .ThrowOnError();
        high.AddProfileFilter(streamId, PWSTR.From("((RES==;FRT>=60,1;SUT==))")).ThrowOnError();

        Functions.MFCreateSensorProfileCollection(out var colObj).ThrowOnError();
        using var collection = new ComObject<IMFSensorProfileCollection>(colObj);
        collection.Object.AddProfile(legacy).ThrowOnError();
        collection.Object.AddProfile(high).ThrowOnError();
        Attributes.Set(Constants.MF_DEVICEMFT_SENSORPROFILE_COLLECTION, collection);

        using var descriptors = new ComObjectArray<IMFStreamDescriptor>(_streams.Length, false);
        for (int i = 0; i < descriptors.Length; i++)
        {
            IComObject<IMFStreamDescriptor> desc = _streams[i].StreamDescriptor
                ?? throw new InvalidOperationException($"Stream {i} has no descriptor.");
            descriptors[i] = new ComObject<IMFStreamDescriptor>(desc.Object, false);
        }

        using var pinnedDescriptors = descriptors.Pin();
        Functions
            .MFCreatePresentationDescriptor(
                descriptors.Length,
                pinnedDescriptors.Pointer,
                out var pdObj
            )
            .ThrowOnError();
        _presentationDescriptor = new ComObject<IMFPresentationDescriptor>(pdObj);

        _queue = RawMfCom.CreateEventQueue();
        DiagLog.Info("MediaSource", $"ctor() ready streams={_streams.Length}");
    }

    private int GetStreamIndexById(uint id)
    {
        for (int i = 0; i < _streams.Length; i++)
        {
            if (_streams[i].TryGetStreamId(out uint sid) && sid == id)
                return i;
        }
        return -1;
    }

    public HRESULT BeginGetEvent(nint pCallback, nint punkState)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                DiagLog.Warn("MediaSource", "BeginGetEvent -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.BeginGetEvent(pCallback, punkState);
            if (hr.IsError)
                DiagLog.Warn("MediaSource", $"BeginGetEvent -> hr=0x{hr.Value:X8}");
            return hr;
        }
    }

    public HRESULT EndGetEvent(nint pResult, out nint ppEvent)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                ppEvent = 0;
                DiagLog.Warn("MediaSource", "EndGetEvent -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.EndGetEvent(pResult, out ppEvent);
            if (hr.IsError)
                DiagLog.Warn("MediaSource", $"EndGetEvent -> hr=0x{hr.Value:X8}");
            return hr;
        }
    }

    public HRESULT GetEvent(MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS dwFlags, out nint ppEvent)
    {
        IComObject<IRawMFMediaEventQueue>? queue;
        lock (_lock)
        {
            queue = _queue;
        }

        if (queue is null)
        {
            ppEvent = 0;
            DiagLog.Warn("MediaSource", "GetEvent -> MF_E_SHUTDOWN");
            return Constants.MF_E_SHUTDOWN;
        }

        HRESULT hr = queue.Object.GetEvent((uint)dwFlags, out ppEvent);
        if (hr.IsError)
            DiagLog.Warn("MediaSource", $"GetEvent(flags={dwFlags}) -> hr=0x{hr.Value:X8}");
        return hr;
    }

    public HRESULT QueueEvent(uint met, in Guid guidExtendedType, int hrStatus, nint pvValue)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                DiagLog.Warn("MediaSource", $"QueueEvent(type={met}) -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.QueueEventParamVar(met, guidExtendedType, hrStatus, pvValue);
            if (hr.IsError)
                DiagLog.Warn("MediaSource", $"QueueEvent(type={met}) -> hr=0x{hr.Value:X8}");
            return hr;
        }
    }

    public HRESULT CreatePresentationDescriptor(out nint ppPresentationDescriptor)
    {
        // Clone on every call so each caller gets independent stream-selection flags.
        lock (_lock)
        {
            if (_presentationDescriptor is null)
            {
                ppPresentationDescriptor = 0;
                DiagLog.Warn("MediaSource", "CreatePresentationDescriptor -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _presentationDescriptor.Object.Clone(out var clonedObj);
            if (hr.IsError)
            {
                ppPresentationDescriptor = 0;
                DiagLog.Warn("MediaSource", $"CreatePresentationDescriptor -> hr=0x{hr.Value:X8}");
                return hr;
            }
            using var cloned = new ComObject<IMFPresentationDescriptor>(clonedObj);
            ppPresentationDescriptor =
                DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFPresentationDescriptor>(
                    cloned
                );
            DiagLog.Info("MediaSource", $"CreatePresentationDescriptor -> hr=0x{hr.Value:X8}");
            return ppPresentationDescriptor != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
        }
    }

    public HRESULT GetCharacteristics(out uint pdwCharacteristics)
    {
        pdwCharacteristics = (uint)MFMEDIASOURCE_CHARACTERISTICS.MFMEDIASOURCE_IS_LIVE;
        return Constants.S_OK;
    }

    public HRESULT Pause()
    {
        DiagLog.Info("MediaSource", "Pause() -> MF_E_INVALID_STATE_TRANSITION");
        return Constants.MF_E_INVALID_STATE_TRANSITION;
    }

    public HRESULT Shutdown()
    {
        DiagLog.Info("MediaSource", "Shutdown()");
        lock (_lock)
        {
            if (_queue is null)
            {
                DiagLog.Warn("MediaSource", "Shutdown() already shut down -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }

            foreach (VirtualCamMediaStream stream in _streams)
                stream.Shutdown();

            _ = _queue.Object.Shutdown();
            Interlocked.Exchange(ref _queue, null)?.Dispose();
            Interlocked.Exchange(ref _presentationDescriptor, null)?.Dispose();
            Attributes.NativeObject.DeleteAllItems();
            return Constants.S_OK;
        }
    }

    public unsafe HRESULT Start(
        nint pPresentationDescriptor,
        nint pguidTimeFormat,
        nint pvarStartPosition
    )
    {
        DiagLog.Info(
            "MediaSource",
            $"Start(pd=0x{pPresentationDescriptor:X} guidTimeFormat=0x{pguidTimeFormat:X} startPos=0x{pvarStartPosition:X})"
        );
        if (pPresentationDescriptor == 0)
            return Constants.E_POINTER;

        if (pguidTimeFormat != 0 && *(Guid*)pguidTimeFormat != Guid.Empty)
        {
            DiagLog.Warn(
                "MediaSource",
                $"Start unsupported guidTimeFormat={*(Guid*)pguidTimeFormat:B}"
            );
            return Constants.MF_E_UNSUPPORTED_TIME_FORMAT;
        }

        try
        {
            using var presentationDescriptor = RawMfCom.WrapBorrowed<IMFPresentationDescriptor>(
                pPresentationDescriptor
            );
            if (presentationDescriptor is null)
                return Constants.E_NOINTERFACE;

            lock (_lock)
            {
                IComObject<IRawMFMediaEventQueue>? queue = _queue;
                ComObject<IMFPresentationDescriptor>? pd = _presentationDescriptor;
                if (queue is null || pd is null)
                {
                    DiagLog.Warn("MediaSource", "Start -> MF_E_SHUTDOWN");
                    return Constants.MF_E_SHUTDOWN;
                }

                presentationDescriptor
                    .Object.GetStreamDescriptorCount(out uint count)
                    .ThrowOnError();
                if (count != _streams.Length)
                {
                    DiagLog.Warn(
                        "MediaSource",
                        $"Start stream count mismatch got={count} expected={_streams.Length}"
                    );
                    return Constants.E_INVALIDARG;
                }

                long now = Functions.MFGetSystemTime();

                for (uint i = 0; i < count; i++)
                {
                    presentationDescriptor
                        .Object.GetStreamDescriptorByIndex(i, out BOOL selected, out var descObj)
                        .ThrowOnError();
                    using var descriptor = new ComObject<IMFStreamDescriptor>(descObj);
                    descriptor.Object.GetStreamIdentifier(out uint id).ThrowOnError();

                    int index = GetStreamIndexById(id);
                    if (index < 0)
                        return Constants.E_INVALIDARG;

                    pd.Object.GetStreamDescriptorByIndex(
                            (uint)index,
                            out BOOL wasSelected,
                            out var thisDescObj
                        )
                        .ThrowOnError();
                    using var _ = new ComObject<IMFStreamDescriptor>(thisDescObj);
                    _streams[index].GetStreamState(out MF_STREAM_STATE state).ThrowOnError();

                    DiagLog.Info(
                        "MediaSource",
                        $"Start stream[{index}] id={id} selected={selected} wasSelected={wasSelected} state={state}"
                    );

                    if (selected)
                    {
                        pd.Object.SelectStream((uint)index).ThrowOnError();

                        MF_EVENT_TYPE streamEvent = wasSelected
                            ? MF_EVENT_TYPE.MEUpdatedStream
                            : MF_EVENT_TYPE.MENewStream;

                        DiagLog.Info(
                            "MediaSource",
                            $"Start queueing {streamEvent} for stream[{index}]"
                        );
                        DirectN.Extensions.Com.ComObject.WithComInstanceOfType<IRawMFMediaStream>(
                            _streams[index],
                            unk =>
                                queue
                                    .Object.QueueEventParamUnk(
                                        (uint)streamEvent,
                                        Guid.Empty,
                                        Constants.S_OK,
                                        unk
                                    )
                                    .ThrowOnError(),
                            createIfNeeded: true
                        );

                        descriptor.Object.GetMediaTypeHandler(out var handlerObj).ThrowOnError();
                        using var handler = new ComObject<IMFMediaTypeHandler>(handlerObj);
                        handler.Object.GetCurrentMediaType(out var typeObj).ThrowOnError();
                        using var type = new ComObject<IMFMediaType>(typeObj);

                        _streams[index].Start(type.Object, sendEvent: true).ThrowOnError();
                    }
                    else if (wasSelected)
                    {
                        DiagLog.Info(
                            "MediaSource",
                            $"Start deselecting & stopping stream[{index}]"
                        );
                        pd.Object.DeselectStream((uint)index).ThrowOnError();
                        _streams[index].Stop(sendEvent: false).ThrowOnError();
                    }
                }

                using var pv = new PropVariant(now);
                PROPVARIANT detached = pv.Detached;
                queue
                    .Object.QueueEventParamVar(
                        (uint)MF_EVENT_TYPE.MESourceStarted,
                        Guid.Empty,
                        Constants.S_OK,
                        (nint)(&detached)
                    )
                    .ThrowOnError();
                DiagLog.Info("MediaSource", "Start queued MESourceStarted -> S_OK");
                return Constants.S_OK;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Error("MediaSource", "Start threw exception", ex);
            return ex.HResult;
        }
    }

    public unsafe HRESULT Stop()
    {
        DiagLog.Info("MediaSource", "Stop()");
        try
        {
            lock (_lock)
            {
                IComObject<IRawMFMediaEventQueue>? queue = _queue;
                ComObject<IMFPresentationDescriptor>? pd = _presentationDescriptor;
                if (queue is null || pd is null)
                {
                    DiagLog.Warn("MediaSource", "Stop -> MF_E_SHUTDOWN");
                    return Constants.MF_E_SHUTDOWN;
                }

                long now = Functions.MFGetSystemTime();
                for (int i = 0; i < _streams.Length; i++)
                {
                    _streams[i].Stop(sendEvent: true).ThrowOnError();
                    pd.Object.DeselectStream((uint)i).ThrowOnError();
                }

                using var pv = new PropVariant(now);
                PROPVARIANT detached = pv.Detached;
                queue
                    .Object.QueueEventParamVar(
                        (uint)MF_EVENT_TYPE.MESourceStopped,
                        Guid.Empty,
                        Constants.S_OK,
                        (nint)(&detached)
                    )
                    .ThrowOnError();
                DiagLog.Info("MediaSource", "Stop queued MESourceStopped -> S_OK");
                return Constants.S_OK;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Error("MediaSource", "Stop threw exception", ex);
            return ex.HResult;
        }
    }

    public HRESULT GetSourceAttributes(out nint ppAttributes)
    {
        ppAttributes = DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFAttributes>(
            Attributes.NativeObject
        );
        return ppAttributes != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
    }

    public HRESULT GetStreamAttributes(uint dwStreamIdentifier, out nint ppAttributes)
    {
        lock (_lock)
        {
            int index = GetStreamIndexById(dwStreamIdentifier);
            if (index < 0)
            {
                ppAttributes = 0;
                DiagLog.Warn("MediaSource", $"GetStreamAttributes({dwStreamIdentifier}) -> E_FAIL");
                return Constants.E_FAIL;
            }
            ppAttributes = DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFAttributes>(
                _streams[index].Attributes.NativeObject
            );
            return ppAttributes != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
        }
    }

    // Returning E_NOTIMPL matches Microsoft's SimpleMediaSource sample: Frame Server
    // allocates CPU-lockable IMF2DBuffer2 surfaces and handles GPU upload automatically.
    public HRESULT SetD3DManager(nint pManager)
    {
        DiagLog.Info(
            "MediaSource",
            $"SetD3DManager(manager=0x{pManager:X}) -> E_NOTIMPL (CPU IMF2DBuffer2 path)"
        );
        return Constants.E_NOTIMPL;
    }

    public HRESULT SetDefaultAllocator(uint dwOutputStreamID, nint pAllocator)
    {
        lock (_lock)
        {
            int index = GetStreamIndexById(dwOutputStreamID);
            if (index < 0)
            {
                DiagLog.Warn(
                    "MediaSource",
                    $"SetDefaultAllocator(stream={dwOutputStreamID}) invalid stream -> E_FAIL"
                );
                return Constants.E_FAIL;
            }
            HRESULT hr = _streams[index].SetAllocator(pAllocator);
            DiagLog.Info(
                "MediaSource",
                $"SetDefaultAllocator(stream={dwOutputStreamID}, allocator=0x{pAllocator:X}) -> hr=0x{hr.Value:X8}"
            );
            return hr;
        }
    }

    public HRESULT GetAllocatorUsage(
        uint dwOutputStreamID,
        out uint pdwInputStreamID,
        out MFSampleAllocatorUsage peUsage
    )
    {
        lock (_lock)
        {
            int index = GetStreamIndexById(dwOutputStreamID);
            if (index < 0)
            {
                pdwInputStreamID = 0;
                peUsage = 0;
                DiagLog.Warn(
                    "MediaSource",
                    $"GetAllocatorUsage(stream={dwOutputStreamID}) -> E_FAIL"
                );
                return Constants.E_FAIL;
            }
            pdwInputStreamID = dwOutputStreamID;
            peUsage = VirtualCamMediaStream.GetAllocatorUsage();
            DiagLog.Info(
                "MediaSource",
                $"GetAllocatorUsage(stream={dwOutputStreamID}) -> {peUsage}"
            );
            return Constants.S_OK;
        }
    }

    public HRESULT GetService(in Guid guidService, in Guid riid, out nint ppvObject)
    {
        ppvObject = 0;
        LogUniqueKs(
            $"GetService:{guidService:B}:{riid:B}",
            $"GetService(service={guidService:B}, riid={riid:B}) -> MF_E_UNSUPPORTED_SERVICE"
        );
        return Constants.MF_E_UNSUPPORTED_SERVICE;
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
        var a = Property.Anonymous.Anonymous;
        LogUniqueKs(
            $"KsProp:{a.Set:B}:{a.Id}:{a.Flags}",
            $"KsProperty set={a.Set:B} id={a.Id} flags=0x{a.Flags:X} dataLen={DataLength} -> ERROR_SET_NOT_FOUND"
        );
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
        var a = Method.Anonymous.Anonymous;
        LogUniqueKs(
            $"KsMethod:{a.Set:B}:{a.Id}:{a.Flags}",
            $"KsMethod set={a.Set:B} id={a.Id} flags=0x{a.Flags:X} dataLen={DataLength} -> ERROR_SET_NOT_FOUND"
        );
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
        var a = Event.Anonymous.Anonymous;
        LogUniqueKs(
            $"KsEvent:{a.Set:B}:{a.Id}:{a.Flags}",
            $"KsEvent set={a.Set:B} id={a.Id} flags=0x{a.Flags:X} dataLen={DataLength} -> ERROR_SET_NOT_FOUND"
        );
        return HRESULT.FromWin32(WIN32_ERROR.ERROR_SET_NOT_FOUND);
    }

    private void LogUniqueKs(string key, string message)
    {
        if (_seenKsKeys.TryAdd(key, 1))
            DiagLog.Info("MediaSource", message);
    }

    public void Dispose()
    {
        DiagLog.Info("MediaSource", "Dispose()");
        foreach (VirtualCamMediaStream stream in _streams)
            stream.Dispose();
        DisposeAttributes();
        Interlocked.Exchange(ref _queue, null)?.Dispose();
        Interlocked.Exchange(ref _presentationDescriptor, null)?.Dispose();
        GC.SuppressFinalize(this);
    }
}
