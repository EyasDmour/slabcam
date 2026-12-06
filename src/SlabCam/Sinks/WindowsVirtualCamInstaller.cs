using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SlabCam.Platform;

namespace SlabCam.Sinks;

/// <summary>
/// Manages one-time elevated installation, ACL configuration, and COM registration of
/// <c>SlabCam.VirtualCam.dll</c> for Windows 11's Media Foundation Frame Server.
/// </summary>
public static partial class WindowsVirtualCamInstaller
{
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint RrfRtRegSz = 0x00000002;

    // Locale-independent well-known SIDs:
    //   S-1-5-19     = NT AUTHORITY\LOCAL SERVICE (Windows Camera Frame Server)
    //   S-1-5-32-545 = BUILTIN\Users
    //   S-1-15-2-1   = APPLICATION PACKAGE AUTHORITY\ALL APPLICATION PACKAGES (UWP apps like Windows Camera)
    private const string LocalServiceSid = "*S-1-5-19";
    private const string UsersSid = "*S-1-5-32-545";
    private const string AllAppPackagesSid = "*S-1-15-2-1";

    public static bool IsWindows11OrGreater() =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static string UnsupportedOsMessage =>
        "SlabCam's native virtual camera uses Windows 11 Media Foundation (Windows 11 Build 22000+). "
        + "Windows 10 is not yet supported in this build (future Windows 10 support can be added via a DirectShow filter or OBS fallback).";

    public static bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        string? registeredPath = GetRegisteredDllPath();
        if (string.IsNullOrEmpty(registeredPath) || !File.Exists(registeredPath))
        {
            DiagLog.Info(
                "VCamInstaller",
                $"IsRegistered=false registeredPath={registeredPath ?? "<null>"}"
            );
            return false;
        }

        if (
            !Directory.Exists(VirtualCamProtocol.ProgramDataDir)
            || !Directory.Exists(VirtualCamProtocol.LogsDir)
        )
        {
            DiagLog.Info("VCamInstaller", "IsRegistered=false ProgramDataDir or LogsDir missing");
            return false;
        }

        // If a newer/different bundled DLL sits next to slabcam.exe, trigger automatic re-registration
        // so portable users never accidentally run against a stale installed DLL.
        string? bundledDll = FindBundledVirtualCamDll();
        if (
            !string.IsNullOrEmpty(bundledDll)
            && !string.Equals(
                Path.GetFullPath(bundledDll),
                Path.GetFullPath(registeredPath),
                StringComparison.OrdinalIgnoreCase
            )
            && !FilesMatchSha256(bundledDll, registeredPath)
        )
        {
            DiagLog.Info(
                "VCamInstaller",
                $"IsRegistered=false bundled DLL differs from registered DLL ({bundledDll} vs {registeredPath})"
            );
            return false;
        }

        return true;
    }

    public static string? GetRegisteredDllPath()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}\InprocServer32";
        uint sizeBytes = 2048;
        char[] buffer = new char[sizeBytes / sizeof(char)];
        int rc = RegGetValueW(
            HkeyLocalMachine,
            subKey,
            null,
            RrfRtRegSz,
            out _,
            buffer,
            ref sizeBytes
        );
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
            processDir is not null
                ? Path.Combine(processDir, VirtualCamProtocol.DllFileName)
                : string.Empty,
            processDir is not null
                ? Path.Combine(processDir, "tools", VirtualCamProtocol.DllFileName)
                : string.Empty,
            VirtualCamProtocol.InstalledDllPath,
        ];

        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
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
            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash);
        }
        catch (Exception ex)
        {
            return $"<error:{ex.Message}>";
        }
    }

    private static bool FilesMatchSha256(string a, string b)
    {
        try
        {
            var infoA = new FileInfo(a);
            var infoB = new FileInfo(b);
            if (infoA.Length != infoB.Length)
                return false;
            return string.Equals(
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

    public static bool InstallAndRegister(out string? error)
    {
        error = null;
        DiagLog.Info("VCamInstaller", "InstallAndRegister starting...");
        if (!OperatingSystem.IsWindows())
        {
            error = "Windows virtual camera registration is only supported on Windows.";
            return false;
        }

        if (!IsWindows11OrGreater())
        {
            error = UnsupportedOsMessage;
            DiagLog.Warn("VCamInstaller", error);
            return false;
        }

        string? sourceDll = FindBundledVirtualCamDll();
        if (string.IsNullOrEmpty(sourceDll))
        {
            error = $"Could not find {VirtualCamProtocol.DllFileName} next to slabcam.exe.";
            DiagLog.Error("VCamInstaller", error);
            return false;
        }

        try
        {
            string dllDir = VirtualCamProtocol.InstalledDllDir;
            string dllDst = VirtualCamProtocol.InstalledDllPath;
            string dataDir = VirtualCamProtocol.ProgramDataDir;
            string logsDir = VirtualCamProtocol.LogsDir;

            DiagLog.Info(
                "VCamInstaller",
                $"sourceDll={sourceDll} sha256={ComputeFileSha256(sourceDll)} -> dllDst={dllDst}"
            );
            Directory.CreateDirectory(dllDir);
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(logsDir);

            if (
                !string.Equals(
                    Path.GetFullPath(sourceDll),
                    Path.GetFullPath(dllDst),
                    StringComparison.OrdinalIgnoreCase
                )
            )
                CopyWithInUseFallback(sourceDll, dllDst);

            // Grant LOCAL SERVICE & Users Read+Execute on the DLL folder (Admin-only write).
            if (
                !RunTool(
                    "icacls",
                    [
                        dllDir,
                        "/grant",
                        $"{LocalServiceSid}:(OI)(CI)(RX)",
                        "/grant",
                        $"{UsersSid}:(OI)(CI)(RX)",
                    ],
                    out string? aclErr
                )
            )
            {
                error = $"Failed to set permissions on {dllDir}: {aclErr}";
                DiagLog.Error("VCamInstaller", error);
                return false;
            }

            // Grant LOCAL SERVICE Read-only and Users Modify on ProgramData\SlabCam for frame.shm.
            if (
                !RunTool(
                    "icacls",
                    [
                        dataDir,
                        "/grant",
                        $"{LocalServiceSid}:(OI)(CI)(R)",
                        "/grant",
                        $"{UsersSid}:(OI)(CI)(M)",
                    ],
                    out aclErr
                )
            )
            {
                error = $"Failed to set permissions on {dataDir}: {aclErr}";
                DiagLog.Error("VCamInstaller", error);
                return false;
            }

            // Grant LOCAL SERVICE, Users, and ALL APPLICATION PACKAGES Modify on ProgramData\SlabCam\logs
            // so Frame Server, slabcam.exe, and UWP apps (Windows Camera) can all write per-process logs.
            if (
                !RunTool(
                    "icacls",
                    [
                        logsDir,
                        "/grant",
                        $"{LocalServiceSid}:(OI)(CI)(M)",
                        "/grant",
                        $"{UsersSid}:(OI)(CI)(M)",
                        "/grant",
                        $"{AllAppPackagesSid}:(OI)(CI)(M)",
                    ],
                    out aclErr
                )
            )
            {
                error = $"Failed to set permissions on {logsDir}: {aclErr}";
                DiagLog.Error("VCamInstaller", error);
                return false;
            }

            string regsvr32 = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
            if (!RunTool(regsvr32, ["/s", dllDst], out string? regErr))
            {
                error = $"regsvr32 failed for {dllDst}: {regErr}";
                DiagLog.Error("VCamInstaller", error);
                return false;
            }

            DiagLog.Info(
                "VCamInstaller",
                $"InstallAndRegister succeeded. Registered path={GetRegisteredDllPath() ?? "<null>"}"
            );
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            DiagLog.Error("VCamInstaller", "InstallAndRegister threw exception", ex);
            return false;
        }
    }

    public static bool UnregisterAndRemove(out string? error)
    {
        error = null;
        DiagLog.Info("VCamInstaller", "UnregisterAndRemove starting...");
        if (!OperatingSystem.IsWindows())
            return true;

        try
        {
            string? registered = GetRegisteredDllPath();
            string dllPath = !string.IsNullOrEmpty(registered)
                ? registered
                : VirtualCamProtocol.InstalledDllPath;
            if (File.Exists(dllPath))
            {
                string regsvr32 = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
                _ = RunTool(regsvr32, ["/u", "/s", dllPath], out _);
            }

            string subKey = $@"Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}";
            _ = RegDeleteTreeW(HkeyLocalMachine, subKey);

            TryDeleteDirectory(VirtualCamProtocol.InstalledDllDir);
            TryDeleteDirectory(VirtualCamProtocol.ProgramDataDir);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            DiagLog.Error("VCamInstaller", "UnregisterAndRemove threw exception", ex);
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

        DiagLog.Info("VCamInstaller", $"Launching elevated self: {exePath} {arg}");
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
            DiagLog.Info("VCamInstaller", $"Elevated self exited with code {proc.ExitCode}");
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
            DiagLog.Error("VCamInstaller", "RunElevatedSelfAsync failed", ex);
            return (false, $"Virtual camera registration was cancelled or failed: {ex.Message}");
        }
    }

    private static void CopyWithInUseFallback(string src, string dst)
    {
        try
        {
            File.Copy(src, dst, overwrite: true);
        }
        catch (IOException ex) when (File.Exists(dst))
        {
            string stale = dst + ".old." + Environment.TickCount64;
            DiagLog.Warn(
                "VCamInstaller",
                $"Destination DLL locked ({ex.Message}); renaming to {stale} and copying new DLL."
            );
            File.Move(dst, stale, overwrite: true);
            File.Copy(src, dst, overwrite: true);
        }
    }

    private static bool RunTool(string fileName, IEnumerable<string> args, out string? error)
    {
        error = null;
        string[] argList = [.. args];
        DiagLog.Info("VCamInstaller", $"RunTool: {fileName} {string.Join(' ', argList)}");
        ProcessStartInfo psi = ToolPaths.CreateStartInfo(fileName, argList);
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
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch { }
            error = $"{fileName} timed out.";
            return false;
        }

        DiagLog.Info(
            "VCamInstaller",
            $"RunTool exit={proc.ExitCode} stdout={stdout.Trim()} stderr={stderr.Trim()}"
        );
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
        catch { }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(
        nint hKey,
        string lpSubKey,
        string? lpValue,
        uint dwFlags,
        out uint pdwType,
        [Out] char[] pvData,
        ref uint pcbData
    );

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteTreeW(nint hKey, string lpSubKey);
}
