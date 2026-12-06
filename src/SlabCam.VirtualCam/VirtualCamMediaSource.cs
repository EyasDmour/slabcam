using System.Collections.Concurrent;

namespace SlabCam.VirtualCam;

[GeneratedComClass]
public partial class VirtualCamMediaSource
    : IMFAttributes,
        IRawMFMediaSourceEx,
        IRawMFMediaSource,
        IRawMFMediaEventGenerator,
        IMFSampleAllocatorControl,
        IMFGetService,
        IKsControl,
        IDisposable
{
    private readonly Lock _lock = new();
    private readonly MFAttributes _attributes;
    private readonly VirtualCamMediaStream[] _streams;
    private readonly ConcurrentDictionary<string, int> _seenKsKeys = new();
    private IComObject<IRawMFMediaEventQueue>? _queue;
    private ComObject<IMFPresentationDescriptor>? _presentationDescriptor;

    public VirtualCamMediaSource()
    {
        DiagLog.Info("MediaSource", "ctor() initializing...");
        _attributes = new MFAttributes(nameof(VirtualCamMediaSource));
        _streams = [new VirtualCamMediaStream(this, 0)];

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
        _attributes.Set(Constants.MF_DEVICEMFT_SENSORPROFILE_COLLECTION, collection);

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

    public HRESULT BeginGetEvent(nint callback, nint state)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                DiagLog.Warn("MediaSource", "BeginGetEvent -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.BeginGetEvent(callback, state);
            if (hr.IsError)
                DiagLog.Warn("MediaSource", $"BeginGetEvent -> hr=0x{hr.Value:X8}");
            return hr;
        }
    }

    public HRESULT EndGetEvent(nint result, out nint evt)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                evt = 0;
                DiagLog.Warn("MediaSource", "EndGetEvent -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.EndGetEvent(result, out evt);
            if (hr.IsError)
                DiagLog.Warn("MediaSource", $"EndGetEvent -> hr=0x{hr.Value:X8}");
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
            DiagLog.Warn("MediaSource", "GetEvent -> MF_E_SHUTDOWN");
            return Constants.MF_E_SHUTDOWN;
        }

        HRESULT hr = queue.Object.GetEvent((uint)flags, out evt);
        if (hr.IsError)
            DiagLog.Warn("MediaSource", $"GetEvent(flags={flags}) -> hr=0x{hr.Value:X8}");
        return hr;
    }

    public HRESULT QueueEvent(uint type, in Guid extendedType, int hrStatus, nint value)
    {
        lock (_lock)
        {
            if (_queue is null)
            {
                DiagLog.Warn("MediaSource", $"QueueEvent(type={type}) -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _queue.Object.QueueEventParamVar(type, extendedType, hrStatus, value);
            if (hr.IsError)
                DiagLog.Warn("MediaSource", $"QueueEvent(type={type}) -> hr=0x{hr.Value:X8}");
            return hr;
        }
    }

    public HRESULT CreatePresentationDescriptor(out nint presentationDescriptor)
    {
        lock (_lock)
        {
            if (_presentationDescriptor is null)
            {
                presentationDescriptor = 0;
                DiagLog.Warn("MediaSource", "CreatePresentationDescriptor -> MF_E_SHUTDOWN");
                return Constants.MF_E_SHUTDOWN;
            }
            HRESULT hr = _presentationDescriptor.Object.Clone(out var clonedObj);
            if (hr.IsError)
            {
                presentationDescriptor = 0;
                DiagLog.Warn("MediaSource", $"CreatePresentationDescriptor -> hr=0x{hr.Value:X8}");
                return hr;
            }
            using var cloned = new ComObject<IMFPresentationDescriptor>(clonedObj);
            presentationDescriptor =
                DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFPresentationDescriptor>(
                    cloned
                );
            DiagLog.Info("MediaSource", $"CreatePresentationDescriptor -> hr=0x{hr.Value:X8}");
            return presentationDescriptor != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
        }
    }

    public HRESULT GetCharacteristics(out uint characteristics)
    {
        characteristics = (uint)MFMEDIASOURCE_CHARACTERISTICS.MFMEDIASOURCE_IS_LIVE;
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
            _attributes.NativeObject.DeleteAllItems();
            return Constants.S_OK;
        }
    }

    public unsafe HRESULT Start(
        nint pPresentationDescriptor,
        nint guidTimeFormat,
        nint startPosition
    )
    {
        DiagLog.Info(
            "MediaSource",
            $"Start(pd=0x{pPresentationDescriptor:X} guidTimeFormat=0x{guidTimeFormat:X} startPos=0x{startPosition:X})"
        );
        if (pPresentationDescriptor == 0)
            return Constants.E_POINTER;

        if (guidTimeFormat != 0 && *(Guid*)guidTimeFormat != Guid.Empty)
        {
            DiagLog.Warn(
                "MediaSource",
                $"Start unsupported guidTimeFormat={*(Guid*)guidTimeFormat:B}"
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

    public HRESULT GetSourceAttributes(out nint attributes)
    {
        attributes = DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFAttributes>(
            _attributes.NativeObject
        );
        return attributes != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
    }

    public HRESULT GetStreamAttributes(uint streamIdentifier, out nint attributes)
    {
        lock (_lock)
        {
            int index = GetStreamIndexById(streamIdentifier);
            if (index < 0)
            {
                attributes = 0;
                DiagLog.Warn("MediaSource", $"GetStreamAttributes({streamIdentifier}) -> E_FAIL");
                return Constants.E_FAIL;
            }
            attributes = DirectN.Extensions.Com.ComObject.ToComInstanceOfType<IMFAttributes>(
                _streams[index].Attributes.NativeObject
            );
            return attributes != 0 ? Constants.S_OK : Constants.E_NOINTERFACE;
        }
    }

    // Returning E_NOTIMPL matches Microsoft's SimpleMediaSource sample: Frame Server
    // allocates CPU-lockable IMF2DBuffer2 surfaces and handles GPU upload automatically.
    public HRESULT SetD3DManager(nint manager)
    {
        DiagLog.Info(
            "MediaSource",
            $"SetD3DManager(manager=0x{manager:X}) -> E_NOTIMPL (CPU IMF2DBuffer2 path)"
        );
        return Constants.E_NOTIMPL;
    }

    public HRESULT SetDefaultAllocator(uint outputStreamID, nint allocator)
    {
        lock (_lock)
        {
            int index = GetStreamIndexById(outputStreamID);
            if (index < 0)
            {
                DiagLog.Warn(
                    "MediaSource",
                    $"SetDefaultAllocator(stream={outputStreamID}) invalid stream -> E_FAIL"
                );
                return Constants.E_FAIL;
            }
            HRESULT hr = _streams[index].SetAllocator(allocator);
            DiagLog.Info(
                "MediaSource",
                $"SetDefaultAllocator(stream={outputStreamID}, allocator=0x{allocator:X}) -> hr=0x{hr.Value:X8}"
            );
            return hr;
        }
    }

    public HRESULT GetAllocatorUsage(
        uint outputStreamID,
        out uint inputStreamID,
        out MFSampleAllocatorUsage usage
    )
    {
        lock (_lock)
        {
            int index = GetStreamIndexById(outputStreamID);
            if (index < 0)
            {
                inputStreamID = 0;
                usage = 0;
                DiagLog.Warn(
                    "MediaSource",
                    $"GetAllocatorUsage(stream={outputStreamID}) -> E_FAIL"
                );
                return Constants.E_FAIL;
            }
            inputStreamID = outputStreamID;
            usage = VirtualCamMediaStream.GetAllocatorUsage();
            DiagLog.Info("MediaSource", $"GetAllocatorUsage(stream={outputStreamID}) -> {usage}");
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
        _attributes.Dispose();
        Interlocked.Exchange(ref _queue, null)?.Dispose();
        Interlocked.Exchange(ref _presentationDescriptor, null)?.Dispose();
        GC.SuppressFinalize(this);
    }

    HRESULT IMFAttributes.Compare(
        IMFAttributes? pTheirs,
        MF_ATTRIBUTES_MATCH_TYPE MatchType,
        out BOOL pbResult
    ) => ((IMFAttributes)_attributes).Compare(pTheirs, MatchType, out pbResult);

    HRESULT IMFAttributes.CompareItem(in Guid guidKey, in PROPVARIANT Value, out BOOL pbResult) =>
        ((IMFAttributes)_attributes).CompareItem(guidKey, Value, out pbResult);

    HRESULT IMFAttributes.CopyAllItems(IMFAttributes? pDest) =>
        ((IMFAttributes)_attributes).CopyAllItems(pDest);

    HRESULT IMFAttributes.DeleteAllItems() => ((IMFAttributes)_attributes).DeleteAllItems();

    HRESULT IMFAttributes.DeleteItem(in Guid guidKey) =>
        ((IMFAttributes)_attributes).DeleteItem(guidKey);

    HRESULT IMFAttributes.GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize) =>
        ((IMFAttributes)_attributes).GetAllocatedBlob(guidKey, out ppBuf, out pcbSize);

    HRESULT IMFAttributes.GetAllocatedString(
        in Guid guidKey,
        out PWSTR ppwszValue,
        out uint pcchLength
    ) => ((IMFAttributes)_attributes).GetAllocatedString(guidKey, out ppwszValue, out pcchLength);

    HRESULT IMFAttributes.GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize) =>
        ((IMFAttributes)_attributes).GetBlob(guidKey, pBuf, cbBufSize, pcbBlobSize);

    HRESULT IMFAttributes.GetBlobSize(in Guid guidKey, out uint pcbBlobSize) =>
        ((IMFAttributes)_attributes).GetBlobSize(guidKey, out pcbBlobSize);

    HRESULT IMFAttributes.GetCount(out uint pcItems) =>
        ((IMFAttributes)_attributes).GetCount(out pcItems);

    HRESULT IMFAttributes.GetDouble(in Guid guidKey, out double pfValue) =>
        ((IMFAttributes)_attributes).GetDouble(guidKey, out pfValue);

    HRESULT IMFAttributes.GetGUID(in Guid guidKey, out Guid pguidValue) =>
        ((IMFAttributes)_attributes).GetGUID(guidKey, out pguidValue);

    HRESULT IMFAttributes.GetItem(in Guid guidKey, nint pValue) =>
        ((IMFAttributes)_attributes).GetItem(guidKey, pValue);

    HRESULT IMFAttributes.GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue) =>
        ((IMFAttributes)_attributes).GetItemByIndex(unIndex, out pguidKey, pValue);

    HRESULT IMFAttributes.GetItemType(in Guid guidKey, out MF_ATTRIBUTE_TYPE pType) =>
        ((IMFAttributes)_attributes).GetItemType(guidKey, out pType);

    HRESULT IMFAttributes.GetString(
        in Guid guidKey,
        PWSTR pwszValue,
        uint cchBufSize,
        nint pcchLength
    ) => ((IMFAttributes)_attributes).GetString(guidKey, pwszValue, cchBufSize, pcchLength);

    HRESULT IMFAttributes.GetStringLength(in Guid guidKey, out uint pcchLength) =>
        ((IMFAttributes)_attributes).GetStringLength(guidKey, out pcchLength);

    HRESULT IMFAttributes.GetUINT32(in Guid guidKey, out uint punValue) =>
        ((IMFAttributes)_attributes).GetUINT32(guidKey, out punValue);

    HRESULT IMFAttributes.GetUINT64(in Guid guidKey, out ulong punValue) =>
        ((IMFAttributes)_attributes).GetUINT64(guidKey, out punValue);

    HRESULT IMFAttributes.GetUnknown(in Guid guidKey, in Guid riid, out nint ppv) =>
        ((IMFAttributes)_attributes).GetUnknown(guidKey, riid, out ppv);

    HRESULT IMFAttributes.LockStore() => ((IMFAttributes)_attributes).LockStore();

    HRESULT IMFAttributes.SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize) =>
        ((IMFAttributes)_attributes).SetBlob(guidKey, pBuf, cbBufSize);

    HRESULT IMFAttributes.SetDouble(in Guid guidKey, double fValue) =>
        ((IMFAttributes)_attributes).SetDouble(guidKey, fValue);

    HRESULT IMFAttributes.SetGUID(in Guid guidKey, in Guid guidValue) =>
        ((IMFAttributes)_attributes).SetGUID(guidKey, guidValue);

    HRESULT IMFAttributes.SetItem(in Guid guidKey, in PROPVARIANT Value) =>
        ((IMFAttributes)_attributes).SetItem(guidKey, Value);

    HRESULT IMFAttributes.SetString(in Guid guidKey, PWSTR wszValue) =>
        ((IMFAttributes)_attributes).SetString(guidKey, wszValue);

    HRESULT IMFAttributes.SetUINT32(in Guid guidKey, uint unValue) =>
        ((IMFAttributes)_attributes).SetUINT32(guidKey, unValue);

    HRESULT IMFAttributes.SetUINT64(in Guid guidKey, ulong unValue) =>
        ((IMFAttributes)_attributes).SetUINT64(guidKey, unValue);

    HRESULT IMFAttributes.SetUnknown(in Guid guidKey, nint pUnknown) =>
        ((IMFAttributes)_attributes).SetUnknown(guidKey, pUnknown);

    HRESULT IMFAttributes.UnlockStore() => ((IMFAttributes)_attributes).UnlockStore();
}
