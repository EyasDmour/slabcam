using System.Diagnostics;
using System.Runtime.InteropServices;
using SlabCam.Platform;

namespace SlabCam.Sinks;

/// <summary>
/// Manages one-time elevated installation, ACL configuration, and COM registration of
/// <c>SlabCam.VirtualCam.dll</c> for Windows 11's Media Foundation Frame Server.
///
/// Security model:
/// - <c>SlabCam.VirtualCam.dll</c> is installed into <c>C:\Program Files\Common Files\SlabCam\</c>
///   (Admin-writable only; <c>LOCAL SERVICE</c> and <c>Users</c> have Read &amp; Execute only).
/// - Frame data lives in <c>C:\ProgramData\SlabCam\frame.shm</c>
///   (<c>Users</c> have Modify; <c>LOCAL SERVICE</c> has Read-only).
/// </summary>
public static partial class WindowsVirtualCamInstaller
{
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint KeyRead = 0x20019;
    private const uint RrfRtRegSz = 0x00000002;

    // Locale-independent well-known SIDs:
    //   S-1-5-19     = NT AUTHORITY\LOCAL SERVICE (Windows Camera Frame Server)
    //   S-1-5-32-545 = BUILTIN\Users
    private const string LocalServiceSid = "*S-1-5-19";
    private const string UsersSid = "*S-1-5-32-545";

    public static bool IsWindows11OrGreater() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static string UnsupportedOsMessage =>
        "SlabCam's native virtual camera uses Windows 11 Media Foundation (Windows 11 Build 22000+). " +
        "Windows 10 is not yet supported in this build (future Windows 10 support can be added via a DirectShow filter or OBS fallback).";

    public static bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        string? registeredPath = GetRegisteredDllPath();
        return !string.IsNullOrEmpty(registeredPath)
            && File.Exists(registeredPath)
            && Directory.Exists(VirtualCamProtocol.ProgramDataDir);
    }

    public static string? GetRegisteredDllPath()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}\InprocServer32";
        uint sizeBytes = 2048;
        char[] buffer = new char[sizeBytes / sizeof(char)];
        int rc = RegGetValueW(HkeyLocalMachine, subKey, null, RrfRtRegSz, out _, buffer, ref sizeBytes);
        if (rc != 0 || sizeBytes < sizeof(char))
            return null;

        int charCount = (int)(sizeBytes / sizeof(char));
        if (charCount > 0 && buffer[charCount - 1] == '\0')
            charCount--;

        return new string(buffer, 0, charCount);
    }

    public static string? FindBundledVirtualCamDll()
    {
        string? processDir = Path.GetDirectoryName(Environment.ProcessPath);
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, VirtualCamProtocol.DllFileName),
            Path.Combine(AppContext.BaseDirectory, "tools", VirtualCamProtocol.DllFileName),
            processDir is not null ? Path.Combine(processDir, VirtualCamProtocol.DllFileName) : string.Empty,
            processDir is not null ? Path.Combine(processDir, "tools", VirtualCamProtocol.DllFileName) : string.Empty,
            VirtualCamProtocol.InstalledDllPath,
        ];

        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    public static bool InstallAndRegister(out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Windows virtual camera registration is only supported on Windows.";
            return false;
        }

        if (!IsWindows11OrGreater())
        {
            error = UnsupportedOsMessage;
            return false;
        }

        string? sourceDll = FindBundledVirtualCamDll();
        if (string.IsNullOrEmpty(sourceDll))
        {
            error = $"Could not find {VirtualCamProtocol.DllFileName} next to slabcam.exe.";
            return false;
        }

        try
        {
            string dllDir = VirtualCamProtocol.InstalledDllDir;
            string dllDst = VirtualCamProtocol.InstalledDllPath;
            string dataDir = VirtualCamProtocol.ProgramDataDir;

            Directory.CreateDirectory(dllDir);
            Directory.CreateDirectory(dataDir);

            if (!string.Equals(Path.GetFullPath(sourceDll), Path.GetFullPath(dllDst), StringComparison.OrdinalIgnoreCase))
                CopyWithInUseFallback(sourceDll, dllDst);

            // Grant LOCAL SERVICE & Users Read+Execute on the DLL folder (Admin-only write).
            if (!RunTool("icacls", [dllDir, "/grant", $"{LocalServiceSid}:(OI)(CI)(RX)", "/grant", $"{UsersSid}:(OI)(CI)(RX)"], out string? aclErr))
            {
                error = $"Failed to set permissions on {dllDir}: {aclErr}";
                return false;
            }

            // Grant LOCAL SERVICE Read-only and Users Modify on ProgramData\SlabCam for frame.shm.
            if (!RunTool("icacls", [dataDir, "/grant", $"{LocalServiceSid}:(OI)(CI)(R)", "/grant", $"{UsersSid}:(OI)(CI)(M)"], out aclErr))
            {
                error = $"Failed to set permissions on {dataDir}: {aclErr}";
                return false;
            }

            string regsvr32 = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
            if (!RunTool(regsvr32, ["/s", dllDst], out string? regErr))
            {
                error = $"regsvr32 failed for {dllDst}: {regErr}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool UnregisterAndRemove(out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
            return true;

        try
        {
            string? registered = GetRegisteredDllPath();
            string dllPath = !string.IsNullOrEmpty(registered) ? registered : VirtualCamProtocol.InstalledDllPath;
            if (File.Exists(dllPath))
            {
                string regsvr32 = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
                _ = RunTool(regsvr32, ["/u", "/s", dllPath], out _);
            }

            // Best-effort cleanup of registry key and directories (files may remain locked briefly by FrameServer).
            string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}";
            _ = RegDeleteTreeW(HkeyLocalMachine, subKey);

            TryDeleteDirectory(VirtualCamProtocol.InstalledDllDir);
            TryDeleteDirectory(VirtualCamProtocol.ProgramDataDir);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static async Task<(bool Success, string? Error)> RunElevatedSelfAsync(string arg, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "Only supported on Windows.");

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return (false, "Cannot locate slabcam.exe for elevated virtual camera registration.");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arg,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
                return (false, "Failed to launch elevated virtual camera registration.");

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0)
                return (false, $"Virtual camera registration exited with code {proc.ExitCode}.");

            return (true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"Virtual camera registration was cancelled or failed: {ex.Message}");
        }
    }

    private static void CopyWithInUseFallback(string src, string dst)
    {
        try
        {
            File.Copy(src, dst, overwrite: true);
        }
        catch (IOException) when (File.Exists(dst))
        {
            // If Frame Server currently holds the previous DLL open, rename it aside and copy the new one.
            string stale = dst + ".old." + Environment.TickCount64;
            File.Move(dst, stale, overwrite: true);
            File.Copy(src, dst, overwrite: true);
        }
    }

    private static bool RunTool(string fileName, IEnumerable<string> args, out string? error)
    {
        error = null;
        ProcessStartInfo psi = ToolPaths.CreateStartInfo(fileName, args);
        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            error = $"Could not start {fileName}.";
            return false;
        }

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        if (!proc.HasExited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            error = $"{fileName} timed out.";
            return false;
        }

        if (proc.ExitCode != 0)
        {
            error = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            if (string.IsNullOrEmpty(error))
                error = $"exit code {proc.ExitCode}";
            return false;
        }

        return true;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore if FrameServer still holds a handle; OS will clean up on next restart.
        }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(
        nint hKey,
        string lpSubKey,
        string? lpValue,
        uint dwFlags,
        out uint pdwType,
        [Out] char[] pvData,
        ref uint pcbData);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteTreeW(nint hKey, string lpSubKey);
}
