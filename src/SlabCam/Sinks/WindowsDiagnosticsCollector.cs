using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using SlabCam.Platform;

namespace SlabCam.Sinks;

/// <summary>
/// Collects all per-process SlabCam and Frame Server logs plus Windows virtual camera
/// registry/ACL/service diagnostics into a single zip file for easy bug reporting.
/// Invoked via <c>slabcam.exe --collect-logs</c> or <c>Collect-SlabCam-Logs.cmd</c>.
/// </summary>
public static class WindowsDiagnosticsCollector
{
    public static bool Collect(out string zipPath, out string? error)
    {
        error = null;
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string outDir =
            !string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop)
                ? desktop
                : Environment.CurrentDirectory;

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        zipPath = Path.Combine(outDir, $"SlabCam-Diagnostics-{stamp}.zip");

        try
        {
            using FileStream zipStream = new(
                zipPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None
            );
            using ZipArchive archive = new(zipStream, ZipArchiveMode.Create);

            // 1. Write system-info.txt snapshot.
            ZipArchiveEntry infoEntry = archive.CreateEntry(
                "system-info.txt",
                CompressionLevel.Optimal
            );
            using (StreamWriter sw = new(infoEntry.Open(), new UTF8Encoding(false)))
            {
                sw.WriteLine($"Generated: {DateTime.Now:O}");
                sw.WriteLine(
                    $"OS: {Environment.OSVersion} (Win11+={WindowsVirtualCamInstaller.IsWindows11OrGreater()})"
                );
                sw.WriteLine(
                    $"64BitOS={Environment.Is64BitOperatingSystem} 64BitProc={Environment.Is64BitProcess}"
                );
                sw.WriteLine($"User: {Environment.UserDomainName}\\{Environment.UserName}");
                sw.WriteLine($"ProcessPath: {Environment.ProcessPath ?? "<null>"}");
                sw.WriteLine($"BaseDirectory: {AppContext.BaseDirectory}");
                sw.WriteLine(
                    $"RegisteredDllPath: {WindowsVirtualCamInstaller.GetRegisteredDllPath() ?? "<none>"}"
                );
                sw.WriteLine(
                    $"BundledDllPath: {WindowsVirtualCamInstaller.FindBundledVirtualCamDll() ?? "<none>"}"
                );
                if (File.Exists(VirtualCamProtocol.InstalledDllPath))
                {
                    var fi = new FileInfo(VirtualCamProtocol.InstalledDllPath);
                    sw.WriteLine(
                        $"InstalledDll: {fi.FullName} size={fi.Length} sha256={WindowsVirtualCamInstaller.ComputeFileSha256(fi.FullName)}"
                    );
                }
                else
                {
                    sw.WriteLine(
                        $"InstalledDll: <missing at {VirtualCamProtocol.InstalledDllPath}>"
                    );
                }

                sw.WriteLine();
                sw.WriteLine("=== Shared Memory Header (frame.shm) ===");
                sw.WriteLine(ReadSharedHeaderSummary());

                if (OperatingSystem.IsWindows())
                {
                    WriteCommandSection(
                        sw,
                        "Registry CLSID",
                        "reg",
                        [
                            "query",
                            $@"HKLM\Software\Classes\CLSID\{VirtualCamProtocol.ClsidGuid:B}",
                            "/s",
                        ]
                    );
                    WriteCommandSection(
                        sw,
                        "ACL InstalledDllDir",
                        "icacls",
                        [VirtualCamProtocol.InstalledDllDir]
                    );
                    WriteCommandSection(
                        sw,
                        "ACL ProgramDataDir",
                        "icacls",
                        [VirtualCamProtocol.ProgramDataDir]
                    );
                    WriteCommandSection(sw, "ACL LogsDir", "icacls", [VirtualCamProtocol.LogsDir]);
                    WriteCommandSection(sw, "Service FrameServer", "sc", ["query", "FrameServer"]);
                    WriteCommandSection(
                        sw,
                        "Service FrameServerMonitor",
                        "sc",
                        ["query", "FrameServerMonitor"]
                    );
                }

                string adb = ToolPaths.FindBundledTool("adb");
                if (!string.IsNullOrEmpty(adb))
                    WriteCommandSection(sw, "ADB Devices", adb, ["devices", "-l"]);
            }

            // 2. Include Frame Server, app, temp, and AppLog files from all supported locations.
            HashSet<string> added = new(StringComparer.OrdinalIgnoreCase);
            AddLogsFromDir(archive, VirtualCamProtocol.LogsDir, "logs", added);
            AddLogsFromDir(
                archive,
                Path.Combine(Path.GetTempPath(), "SlabCam", "logs"),
                "temp-logs",
                added
            );
            string localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData
            );
            AddLogsFromDir(
                archive,
                Path.Combine(localAppData, "SlabCam", "logs"),
                "app-logs",
                added
            );

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void AddLogsFromDir(
        ZipArchive archive,
        string dir,
        string prefix,
        HashSet<string> added
    )
    {
        if (!Directory.Exists(dir))
            return;

        foreach (string file in Directory.GetFiles(dir, "*.log"))
        {
            string entryName = $"{prefix}/{Path.GetFileName(file)}";
            if (!added.Add(entryName))
                continue;

            try
            {
                using FileStream src = new(
                    file,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                using Stream dst = entry.Open();
                src.CopyTo(dst);
            }
            catch
            {
                // Skip unreadable locked files.
            }
        }
    }

    private static unsafe string ReadSharedHeaderSummary()
    {
        string path = VirtualCamProtocol.SharedFramePath;
        if (!File.Exists(path))
            return $"<missing: {path}>";

        try
        {
            using FileStream fs = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            byte[] buf = new byte[sizeof(VirtualCamSharedHeader)];
            int read = fs.Read(buf, 0, buf.Length);
            if (read < buf.Length)
                return $"fileSize={fs.Length} (too small for header)";

            fixed (byte* p = buf)
            {
                VirtualCamSharedHeader h = *(VirtualCamSharedHeader*)p;
                double hbAgeMs =
                    (DateTime.UtcNow.Ticks - h.HeartbeatUtcTicks)
                    / (double)TimeSpan.TicksPerMillisecond;
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"fileSize={fs.Length} magic=0x{h.Magic:X8} ver={h.Version} state={h.State} dims={h.Width}x{h.Height} "
                        + $"fps={h.FpsNum}/{h.FpsDen} seq={h.FrameSeq} hbAgeMs={hbAgeMs:F1}"
                );
            }
        }
        catch (Exception ex)
        {
            return $"<read error: {ex.Message}>";
        }
    }

    private static void WriteCommandSection(
        StreamWriter sw,
        string title,
        string exe,
        string[] args
    )
    {
        sw.WriteLine();
        sw.WriteLine($"=== {title} ({exe} {string.Join(' ', args)}) ===");
        try
        {
            ProcessStartInfo psi = ToolPaths.CreateStartInfo(exe, args);
            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                sw.WriteLine("<failed to start>");
                return;
            }
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            sw.WriteLine($"exit={proc.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stdout))
                sw.WriteLine(stdout.TrimEnd());
            if (!string.IsNullOrWhiteSpace(stderr))
                sw.WriteLine("STDERR: " + stderr.TrimEnd());
        }
        catch (Exception ex)
        {
            sw.WriteLine($"<error: {ex.Message}>");
        }
    }
}
