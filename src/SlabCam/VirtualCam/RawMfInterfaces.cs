namespace SlabCam.VirtualCam;

// Raw-pointer Media Foundation COM interfaces with exact official IIDs and vtable layouts.
// Using raw `nint` parameters on hot-path event delivery (BeginGetEvent / EndGetEvent / GetEvent)
// avoids UniqueComInterfaceMarshaller creating un-finalized managed ComObject RCWs that otherwise
// keep IMFMediaEvent (and its pooled IMFSample) alive on the Gen 0 heap until GC runs.

[GeneratedComInterface, Guid("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d")]
public partial interface IRawMFMediaEventGenerator
{
    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetEvent(MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS dwFlags, out nint ppEvent);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT BeginGetEvent(nint pCallback, nint punkState);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT EndGetEvent(nint pResult, out nint ppEvent);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT QueueEvent(uint met, in Guid guidExtendedType, int hrStatus, nint pvValue);
}

[GeneratedComInterface, Guid("36f846fc-2256-48b6-b58e-e2b638316581")]
public partial interface IRawMFMediaEventQueue
{
    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetEvent(uint dwFlags, out nint ppEvent);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT BeginGetEvent(nint pCallback, nint punkState);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT EndGetEvent(nint pResult, out nint ppEvent);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT QueueEvent(nint pEvent);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT QueueEventParamVar(uint met, in Guid guidExtendedType, int hrStatus, nint pvValue);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT QueueEventParamUnk(uint met, in Guid guidExtendedType, int hrStatus, nint pUnk);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT Shutdown();
}

[GeneratedComInterface, Guid("d182108f-4ec6-443f-aa42-a71106ec825f")]
public partial interface IRawMFMediaStream : IRawMFMediaEventGenerator
{
    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetMediaSource(out nint ppMediaSource);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetStreamDescriptor(out nint ppStreamDescriptor);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT RequestSample(nint pToken);
}

[GeneratedComInterface, Guid("c5bc37d6-75c7-46a1-a132-81b5f723c20f")]
public partial interface IRawMFMediaStream2 : IRawMFMediaStream
{
    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT SetStreamState(MF_STREAM_STATE value);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetStreamState(out MF_STREAM_STATE value);
}

[GeneratedComInterface, Guid("279a808d-aec7-40c8-9c6b-a6b492c78a66")]
public partial interface IRawMFMediaSource : IRawMFMediaEventGenerator
{
    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetCharacteristics(out uint pdwCharacteristics);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT CreatePresentationDescriptor(out nint ppPresentationDescriptor);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT Start(nint pPresentationDescriptor, nint pguidTimeFormat, nint pvarStartPosition);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT Stop();

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT Pause();

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT Shutdown();
}

[GeneratedComInterface, Guid("3c9b2eb9-86d5-4514-a394-f56664f9f0d8")]
public partial interface IRawMFMediaSourceEx : IRawMFMediaSource
{
    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetSourceAttributes(out nint ppAttributes);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT GetStreamAttributes(uint dwStreamIdentifier, out nint ppAttributes);

    [PreserveSig]
    [return: MarshalAs(UnmanagedType.Error)]
    HRESULT SetD3DManager(nint pManager);
}

internal static partial class RawMfCom
{
    [LibraryImport("mfplat.dll", EntryPoint = "MFCreateEventQueue")]
    internal static partial int MFCreateEventQueueRaw(out nint ppMediaEventQueue);

    internal static IComObject<IRawMFMediaEventQueue> CreateEventQueue()
    {
        new HRESULT(MFCreateEventQueueRaw(out nint ptr)).ThrowOnError();
        IComObject<IRawMFMediaEventQueue>? queue =
            DirectN.Extensions.Com.ComObject.FromPointer<IRawMFMediaEventQueue>(ptr);
        return queue
            ?? throw new InvalidOperationException(
                "MFCreateEventQueue returned a pointer that does not implement IMFMediaEventQueue."
            );
    }

    /// <summary>
    /// Wraps a borrowed COM IN-parameter pointer without stealing the caller's reference.
    /// The returned <see cref="IComObject{T}"/> owns its own +1 reference and releases it on Dispose().
    /// </summary>
    internal static IComObject<T>? WrapBorrowed<T>(nint ptr)
    {
        if (ptr == 0)
            return null;

        object obj = DirectN.Extensions.Com.ComObject.ComWrappers.GetOrCreateObjectForComInstance(
            ptr,
            CreateObjectFlags.UniqueInstance
        );
        if (obj is T typed)
            return new ComObject<T>(typed, releaseOnDispose: true);

        if (obj is System.Runtime.InteropServices.Marshalling.ComObject co)
            co.FinalRelease();

        return null;
    }

    /// <summary>
    /// Creates an independent owned <see cref="IComObject{T}"/> reference from an existing COM wrapper.
    /// </summary>
    internal static IComObject<T>? AddRefClone<T>(object comObject)
    {
        nint ptr = DirectN.Extensions.Com.ComObject.ToComInstanceOfType<T>(comObject);
        if (ptr == 0)
            return null;

        return DirectN.Extensions.Com.ComObject.FromPointer<T>(ptr);
    }
}

internal static partial class NativeMethods
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint hObject);
}
