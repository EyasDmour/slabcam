using System.ComponentModel;

namespace SlabCam.VirtualCam.Hosting;

/// <summary>
/// NativeAOT COM server entry points for <c>SlabCam.VirtualCam.dll</c>.
/// Adapted from Simon Mourier's VCamNetSample (MIT License).
/// </summary>
public static partial class ComHosting
{
    private static readonly nint HkeyLocalMachine = new(unchecked((int)0x80000002));

    // Access rights bitmask: the permissions you're asking for when opening the key
    private const uint KeyWrite = 0x20006;

    // A type tag meaning "this registry value is a string"
    private const uint RegSz = 1;

    // A flag telling GetModuleHandleExW "the thing I'm passing is an address inside a module, not a name"
    private const uint GetModuleHandleExFlagFromAddress = 0x00000004;

    // A flag meaning "don't bump the module's reference count"
    private const uint GetModuleHandleExFlagUnchangedRefCount = 0x00000002;

    // Helper function to keep errors from escaping to native code
    private static uint WrapErrors(Func<HRESULT> action)
    {
        try
        {
            HRESULT hr = action();
            return (uint)hr;
        }
        catch (UnauthorizedAccessException)
        {
            return (uint)Constants.E_ACCESSDENIED;
        }
        catch (Exception ex)
        {
            return (uint)ex.HResult;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = nameof(DllRegisterServer))]
    public static uint DllRegisterServer() => WrapErrors(RegisterServer);

    [UnmanagedCallersOnly(EntryPoint = nameof(DllUnregisterServer))]
    public static uint DllUnregisterServer() => WrapErrors(UnregisterServer);

    [UnmanagedCallersOnly(EntryPoint = nameof(DllCanUnloadNow))]
    public static uint DllCanUnloadNow() => (uint)Constants.S_FALSE;

    [UnmanagedCallersOnly(EntryPoint = nameof(DllGetClassObject))]
    public static unsafe uint DllGetClassObject(
        Guid* requestedClassId,
        Guid* requestedInterfaceId,
        nint* interfaceOut // ppv
    )
    {
        try
        {
            if (requestedClassId == null || requestedInterfaceId == null || interfaceOut == null)
                return (uint)Constants.E_POINTER;

            *interfaceOut = 0;

            if (*requestedClassId != VirtualCamProtocol.ClsidGuid)
                return (uint)Constants.CLASS_E_CLASSNOTAVAILABLE;

            nint unk = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(
                new ClassFactory(),
                *requestedInterfaceId
            );
            if (unk == 0)
                return (uint)Constants.E_NOINTERFACE;

            *interfaceOut = unk;
            return (uint)Constants.S_OK;
        }
        catch (Exception ex)
        {
            return (uint)ex.HResult;
        }
    }

    private static HRESULT RegisterServer()
    {
        string dllPath = GetCurrentModulePath();
        string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}\InprocServer32";

        int returnCode = RegCreateKeyExW(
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
        if (returnCode != 0)
        {
            return HRESULT.FromWin32((WIN32_ERROR)returnCode);
        }

        try
        {
            returnCode = SetRegSz(key, null, dllPath);
            if (returnCode != 0)
            {
                return HRESULT.FromWin32((WIN32_ERROR)returnCode);
            }

            returnCode = SetRegSz(key, "ThreadingModel", "Both");
            if (returnCode != 0)
            {
                return HRESULT.FromWin32((WIN32_ERROR)returnCode);
            }
        }
        finally
        {
            _ = RegCloseKey(key);
        }

        return Constants.S_OK;
    }

    private static HRESULT UnregisterServer()
    {
        string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}";
        int returnCode = RegDeleteTreeW(HkeyLocalMachine, subKey);
        if (returnCode != 0 && returnCode != 2)
        {
            return HRESULT.FromWin32((WIN32_ERROR)returnCode);
        }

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
