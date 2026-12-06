namespace SlabCam.VirtualCam;

[Guid(VirtualCamProtocol.Clsid)]
[GeneratedComClass]
public sealed partial class VirtualCamActivator : MfAttributesBase, IMFActivate, IDisposable
{
    // Undocumented Frame Server attribute carrying the consuming client process PID.
    private static readonly Guid MfFrameServerClientContextClientPid = new(
        "5f8d322e-0fe4-43e4-9e50-d83ecd9fc2b8"
    );
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public VirtualCamActivator()
        : base(nameof(VirtualCamActivator))
    {
        DiagLog.Info("Activator", "ctor()");
        SetDefaultAttributes(Attributes.NativeObject);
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
            _ = Attributes.NativeObject.GetCount(out uint attrCount);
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
                _ = Attributes.NativeObject.CopyAllItems(source);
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
        DisposeAttributes();
        GC.SuppressFinalize(this);
    }

    private unsafe string TryDescribeClientPid()
    {
        if (
            Attributes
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
                _ = NativeMethods.CloseHandle(handle);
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
}
