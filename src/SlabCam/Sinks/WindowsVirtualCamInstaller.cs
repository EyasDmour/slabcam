using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace SlabCam.Sinks;

/// <summary>
/// One-time elevated installation, ACL configuration, and COM registration of
/// <c>SlabCam.VirtualCam.dll</c> for Windows 11's Media Foundation Frame Server.
/// </summary>
public static class WindowsVirtualCamInstaller
{
    private const string FrameServerService = "FrameServer";

    // S-1-15-2-1 = ALL APPLICATION PACKAGES (UWP apps such as Windows Camera).
    private const string AllAppPackagesSid = "S-1-15-2-1";

    private static string ClsidKeyPath =>
        $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}";

    public static bool IsWindows11OrGreater() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static string UnsupportedOsMessage =>
        "SlabCam's native virtual camera uses Windows 11 Media Foundation (Windows 11 Build 22000+). "
        + "Windows 10 is not yet supported in this build (future Windows 10 support can be added via a DirectShow filter or OBS fallback).";

    // ---------------------------------------------------------------- state checks

    public static bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        string? registered = GetRegisteredDllPath();
        if (string.IsNullOrEmpty(registered) || !File.Exists(registered))
            return false;

        if (
            !Directory.Exists(VirtualCamProtocol.ProgramDataDir)
            || !Directory.Exists(VirtualCamProtocol.LogsDir)
        )
            return false;

        // A different bundled DLL next to slabcam.exe means the installed one is stale,
        // so portable users never run against an old copy.
        string? bundled = FindBundledVirtualCamDll();
        return bundled is null || SamePath(bundled, registered) || FilesMatch(bundled, registered);
    }

    public static string? GetRegisteredDllPath()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
            $@"{ClsidKeyPath}\InprocServer32"
        );
        return key?.GetValue(null) as string;
    }

    public static string? FindBundledVirtualCamDll()
    {
        string dll = VirtualCamProtocol.DllFileName;
        string?[] roots =
        [
            AppContext.BaseDirectory,
            Path.GetDirectoryName(Environment.ProcessPath),
        ];

        foreach (
            string root in roots
                .Where(r => !string.IsNullOrEmpty(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)!
        )
        {
            foreach (
                string candidate in new[]
                {
                    Path.Combine(root, dll),
                    Path.Combine(root, "tools", dll),
                }
            )
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        return File.Exists(VirtualCamProtocol.InstalledDllPath)
            ? Path.GetFullPath(VirtualCamProtocol.InstalledDllPath)
            : null;
    }

    public static string ComputeFileSha256(string path)
    {
        try
        {
            using FileStream fs = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch (Exception ex)
        {
            return $"<error:{ex.Message}>";
        }
    }

    // ---------------------------------------------------------------- install / uninstall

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
            string dllPath = VirtualCamProtocol.InstalledDllPath;

            // Frame Server keeps the DLL loaded for as long as it runs. Stopping it releases the
            // file, so updates replace the DLL in place. It restarts on demand.
            StopFrameServer();

            Directory.CreateDirectory(dllDir);
            Directory.CreateDirectory(VirtualCamProtocol.ProgramDataDir);
            Directory.CreateDirectory(VirtualCamProtocol.LogsDir);

            if (!SamePath(sourceDll, dllPath))
            {
                try
                {
                    File.Copy(sourceDll, dllPath, overwrite: true);
                }
                catch (IOException)
                {
                    error =
                        "Could not replace the installed virtual camera DLL. "
                        + "Close apps that are using the camera and try again.";
                    return false;
                }
            }

            ConfigureAcls(dllDir);
            WriteRegistration(dllPath);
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
            StopFrameServer();
            Registry.LocalMachine.DeleteSubKeyTree(ClsidKeyPath, throwOnMissingSubKey: false);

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

    public static async Task<(bool Success, string? Error)> RunElevatedSelfAsync(
        string arg,
        CancellationToken ct = default
    )
    {
        if (!OperatingSystem.IsWindows())
            return (false, "Only supported on Windows.");

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return (false, "Cannot locate slabcam.exe for elevated virtual camera registration.");

        try
        {
            using Process? proc = Process.Start(
                new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arg,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                }
            );
            if (proc is null)
                return (false, "Failed to launch elevated virtual camera registration.");

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return proc.ExitCode == 0
                ? (true, null)
                : (false, $"Virtual camera registration exited with code {proc.ExitCode}.");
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

    // ---------------------------------------------------------------- helpers

    // The same three facts DllRegisterServer used to write:
    // CLSID -> DLL path, plus the threading model.
    [SupportedOSPlatform("windows")]
    private static void WriteRegistration(string dllPath)
    {
        using RegistryKey key = Registry.LocalMachine.CreateSubKey(
            $@"{ClsidKeyPath}\InprocServer32"
        );
        key.SetValue(null, dllPath, RegistryValueKind.String);
        key.SetValue("ThreadingModel", "Both", RegistryValueKind.String);
    }

    // Frame Server runs as LOCAL SERVICE, so it needs to read the DLL and the shared frame file.
    [SupportedOSPlatform("windows")]
    private static void ConfigureAcls(string dllDir)
    {
        var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var appPackages = new SecurityIdentifier(AllAppPackagesSid);

        // DLL folder: read + execute only (writes stay admin-only).
        Grant(
            dllDir,
            (localService, FileSystemRights.ReadAndExecute),
            (users, FileSystemRights.ReadAndExecute)
        );

        // Frame data (frame.shm): Frame Server reads, the app writes.
        Grant(
            VirtualCamProtocol.ProgramDataDir,
            (localService, FileSystemRights.Read),
            (users, FileSystemRights.Modify)
        );

        // Logs: Frame Server, the app, and UWP apps (Windows Camera) each write their own log.
        Grant(
            VirtualCamProtocol.LogsDir,
            (localService, FileSystemRights.Modify),
            (users, FileSystemRights.Modify),
            (appPackages, FileSystemRights.Modify)
        );
    }

    [SupportedOSPlatform("windows")]
    private static void Grant(
        string dir,
        params (SecurityIdentifier Sid, FileSystemRights Rights)[] grants
    )
    {
        var info = new DirectoryInfo(dir);
        DirectorySecurity acl = info.GetAccessControl();
        foreach ((SecurityIdentifier sid, FileSystemRights rights) in grants)
        {
            acl.AddAccessRule(
                new FileSystemAccessRule(
                    sid,
                    rights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow
                )
            );
        }

        info.SetAccessControl(acl);
    }

    // Best effort: if it can't be stopped, the copy step reports the real problem.
    [SupportedOSPlatform("windows")]
    private static void StopFrameServer()
    {
        try
        {
            using var service = new ServiceController(FrameServerService);
            if (service.Status == ServiceControllerStatus.Stopped)
                return;

            service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
        }
        catch (Exception) { }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static bool FilesMatch(string a, string b)
    {
        try
        {
            return new FileInfo(a).Length == new FileInfo(b).Length
                && string.Equals(
                    ComputeFileSha256(a),
                    ComputeFileSha256(b),
                    StringComparison.OrdinalIgnoreCase
                );
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
