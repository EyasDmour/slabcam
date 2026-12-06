namespace SlabCam.VirtualCam;

[Guid(VirtualCamProtocol.Clsid)]
[GeneratedComClass]
public partial class VirtualCamActivator : IMFActivate, IMFAttributes, IDisposable
{
    // Undocumented Frame Server attribute carrying the consuming client process PID.
    private static readonly Guid MfFrameServerClientContextClientPid = new(
        "5f8d322e-0fe4-43e4-9e50-d83ecd9fc2b8"
    );
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly MFAttributes _attributes;

    public VirtualCamActivator()
    {
        DiagLog.Info("Activator", "ctor()");
        _attributes = new MFAttributes(nameof(VirtualCamActivator));
        SetDefaultAttributes(_attributes.NativeObject);
    }

    private static void SetDefaultAttributes(IMFAttributes attributes)
    {
        attributes
            .SetUINT32(Constants.MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1)
            .ThrowOnError();
        attributes
            .SetGUID(Constants.MFT_TRANSFORM_CLSID_Attribute, VirtualCamProtocol.ClsidGuid)
            .ThrowOnError();
    }

    public HRESULT ActivateObject(in Guid riid, out nint ppv)
    {
        try
        {
            ppv = 0;
            string clientInfo = TryDescribeClientPid();
            _ = _attributes.NativeObject.GetCount(out uint attrCount);
            DiagLog.Info(
                "Activator",
                $"ActivateObject riid={riid:B} attrCount={attrCount} {clientInfo}"
            );

            if (
                riid == typeof(IRawMFMediaSourceEx).GUID
                || riid == typeof(IRawMFMediaSource).GUID
                || riid == typeof(IUnknown).GUID
            )
            {
                var source = new VirtualCamMediaSource();
                _ = _attributes.NativeObject.CopyAllItems(source);
                SetDefaultAttributes(source);
                ppv = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(source, riid);
                if (ppv != 0)
                {
                    DiagLog.Info("Activator", $"ActivateObject -> S_OK ppv=0x{ppv:X}");
                    return Constants.S_OK;
                }
            }

            DiagLog.Warn("Activator", $"ActivateObject -> E_NOINTERFACE riid={riid:B}");
            return Constants.E_NOINTERFACE;
        }
        catch (Exception ex)
        {
            DiagLog.Error("Activator", $"ActivateObject threw exception riid={riid:B}", ex);
            ppv = 0;
            return ex.HResult;
        }
    }

    public HRESULT DetachObject()
    {
        DiagLog.Info("Activator", "DetachObject()");
        return Constants.S_OK;
    }

    public HRESULT ShutdownObject()
    {
        DiagLog.Info("Activator", "ShutdownObject()");
        return Constants.S_OK;
    }

    public void Dispose()
    {
        DiagLog.Info("Activator", "Dispose()");
        _attributes.Dispose();
        GC.SuppressFinalize(this);
    }

    private unsafe string TryDescribeClientPid()
    {
        if (
            _attributes
                .NativeObject.GetUINT32(MfFrameServerClientContextClientPid, out uint clientPid)
                .IsError
            || clientPid == 0
        )
            return "clientPid=<none>";

        string procName = "<unknown>";
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, clientPid);
        if (handle != 0)
        {
            try
            {
                uint len = 512;
                char* buf = stackalloc char[(int)len];
                if (QueryFullProcessImageNameW(handle, 0, buf, ref len) && len > 0)
                    procName = Path.GetFileName(new string(buf, 0, (int)len));
            }
            finally
            {
                _ = CloseHandle(handle);
            }
        }

        return $"clientPid={clientPid} ({procName})";
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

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
