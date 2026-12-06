using System.ComponentModel;

namespace SlabCam.VirtualCam.Hosting;

/// <summary>
/// NativeAOT COM server entry points for <c>SlabCam.VirtualCam.dll</c>.
/// Adapted from Simon Mourier's VCamNetSample (MIT License).
/// </summary>
public static partial class ComHosting
{
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint KeyWrite = 0x20006;
    private const uint RegSz = 1;
    private const uint GetModuleHandleExFlagFromAddress = 0x00000004;
    private const uint GetModuleHandleExFlagUnchangedRefCount = 0x00000002;
    private static int s_canUnloadLogCount;

    static ComHosting()
    {
        DiagLog.Initialize("vcam");
        try
        {
            DiagLog.Info(
                "ComHosting",
                $"Module loaded: {GetCurrentModulePath()} CLSID={VirtualCamProtocol.ClsidGuid:B}"
            );
        }
        catch (Exception ex)
        {
            DiagLog.Error("ComHosting", "Module path lookup failed in static ctor", ex);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = nameof(DllRegisterServer))]
    public static uint DllRegisterServer() => WrapErrors(nameof(DllRegisterServer), RegisterServer);

    [UnmanagedCallersOnly(EntryPoint = nameof(DllUnregisterServer))]
    public static uint DllUnregisterServer() =>
        WrapErrors(nameof(DllUnregisterServer), UnregisterServer);

    [UnmanagedCallersOnly(EntryPoint = nameof(DllCanUnloadNow))]
    public static uint DllCanUnloadNow()
    {
        int count = Interlocked.Increment(ref s_canUnloadLogCount);
        if (count <= 5)
            DiagLog.Info("ComHosting", $"DllCanUnloadNow call #{count} -> S_FALSE");
        return (uint)Constants.S_FALSE;
    }

    [UnmanagedCallersOnly(EntryPoint = nameof(DllGetClassObject))]
    public static unsafe uint DllGetClassObject(nint rclsid, nint riid, nint ppv) =>
        WrapErrors(nameof(DllGetClassObject), () =>
        {
            if (rclsid == 0 || riid == 0 || ppv == 0)
            {
                DiagLog.Warn(
                    "ComHosting",
                    $"DllGetClassObject null pointer rclsid=0x{rclsid:X} riid=0x{riid:X} ppv=0x{ppv:X}"
                );
                return Constants.E_POINTER;
            }

            *(nint*)ppv = 0;
            Guid clsid = *(Guid*)rclsid;
            Guid iid = *(Guid*)riid;
            DiagLog.Info("ComHosting", $"DllGetClassObject clsid={clsid:B} iid={iid:B}");

            if (clsid != VirtualCamProtocol.ClsidGuid || iid != typeof(IClassFactory).GUID)
            {
                DiagLog.Warn(
                    "ComHosting",
                    $"DllGetClassObject mismatch expectedClsid={VirtualCamProtocol.ClsidGuid:B} expectedIid={typeof(IClassFactory).GUID:B}"
                );
                return Constants.CLASS_E_CLASSNOTAVAILABLE;
            }

            var factory = new ClassFactory();
            nint unk = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(factory, iid);
            *(nint*)ppv = unk;
            HRESULT hr = unk == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;
            DiagLog.Info("ComHosting", $"DllGetClassObject -> hr=0x{hr.Value:X8} unk=0x{unk:X}");
            return hr;
        });

    private static uint WrapErrors(string op, Func<HRESULT> action)
    {
        try
        {
            HRESULT hr = action();
            if (hr.IsError)
                DiagLog.Warn("ComHosting", $"{op} returned error hr=0x{hr.Value:X8}");
            return (uint)hr;
        }
        catch (UnauthorizedAccessException ex)
        {
            DiagLog.Error("ComHosting", $"{op} UnauthorizedAccessException -> E_ACCESSDENIED", ex);
            return (uint)Constants.E_ACCESSDENIED;
        }
        catch (Exception ex)
        {
            DiagLog.Error("ComHosting", $"{op} threw exception -> hr=0x{ex.HResult:X8}", ex);
            return (uint)ex.HResult;
        }
    }

    private static HRESULT RegisterServer()
    {
        string dllPath = GetCurrentModulePath();
        string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}\InprocServer32";
        DiagLog.Info("ComHosting", $"RegisterServer dllPath={dllPath} key=HKLM\\{subKey}");

        int rc = RegCreateKeyExW(
            HkeyLocalMachine,
            subKey,
            0,
            null,
            0,
            KeyWrite,
            0,
            out nint key,
            out _
        );
        if (rc != 0)
        {
            DiagLog.Error("ComHosting", $"RegCreateKeyExW failed rc={rc}");
            return HRESULT.FromWin32((WIN32_ERROR)rc);
        }

        try
        {
            rc = SetRegSz(key, null, dllPath);
            if (rc != 0)
            {
                DiagLog.Error("ComHosting", $"RegSetValueExW (default) failed rc={rc}");
                return HRESULT.FromWin32((WIN32_ERROR)rc);
            }

            rc = SetRegSz(key, "ThreadingModel", "Both");
            if (rc != 0)
            {
                DiagLog.Error("ComHosting", $"RegSetValueExW (ThreadingModel) failed rc={rc}");
                return HRESULT.FromWin32((WIN32_ERROR)rc);
            }
        }
        finally
        {
            _ = RegCloseKey(key);
        }

        DiagLog.Info("ComHosting", "RegisterServer succeeded.");
        return Constants.S_OK;
    }

    private static HRESULT UnregisterServer()
    {
        string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}";
        DiagLog.Info("ComHosting", $"UnregisterServer key=HKLM\\{subKey}");
        int rc = RegDeleteTreeW(HkeyLocalMachine, subKey);
        if (rc != 0 && rc != 2)
        {
            DiagLog.Error("ComHosting", $"RegDeleteTreeW failed rc={rc}");
            return HRESULT.FromWin32((WIN32_ERROR)rc);
        }

        DiagLog.Info("ComHosting", $"UnregisterServer completed rc={rc}.");
        return Constants.S_OK;
    }

    private static unsafe int SetRegSz(nint key, string? valueName, string data)
    {
        ReadOnlySpan<char> chars = data.AsSpan();
        int byteCount = (chars.Length + 1) * sizeof(char);
        fixed (char* pData = data)
        {
            return RegSetValueExW(key, valueName, 0, RegSz, pData, (uint)byteCount);
        }
    }

    private static unsafe string GetCurrentModulePath()
    {
        delegate* unmanaged<uint> ptr = &DllUnregisterServer;
        if (
            !GetModuleHandleExW(
                GetModuleHandleExFlagFromAddress | GetModuleHandleExFlagUnchangedRefCount,
                (nint)ptr,
                out nint module
            )
        )
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        char* buf = stackalloc char[1024];
        uint len = GetModuleFileNameW(module, buf, 1024);
        if (len == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        return new string(buf, 0, (int)len);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(
        uint dwFlags,
        nint lpModuleName,
        out nint phModule
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetModuleFileNameW(
        nint hModule,
        char* lpFilename,
        uint nSize
    );

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyExW(
        nint hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        nint lpSecurityAttributes,
        out nint phkResult,
        out uint lpdwDisposition
    );

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegSetValueExW(
        nint hKey,
        string? lpValueName,
        uint reserved,
        uint dwType,
        void* lpData,
        uint cbData
    );

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteTreeW(nint hKey, string lpSubKey);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint hKey);
}
