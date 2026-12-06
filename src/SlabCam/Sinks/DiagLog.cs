using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SlabCam.Sinks;

/// <summary>
/// Thread-safe, zero-dependency, per-process diagnostic logger shared between
/// <c>slabcam.exe</c> and <c>SlabCam.VirtualCam.dll</c> (running inside Frame Server
/// <c>svchost.exe</c> as <c>LOCAL SERVICE</c> or inside consumer apps).
/// Writes auto-flushed per-process log files to <c>C:\ProgramData\SlabCam\logs\</c>
/// (with automatic fallback to <c>%TEMP%\SlabCam\logs\</c>) and mirrors to
/// <c>OutputDebugStringW</c> on Windows. Never throws.
/// </summary>
public static partial class DiagLog
{
    private static readonly Lock Sync = new();
    private static StreamWriter? s_writer;
    private static string s_prefix = "slabcam";
    private static string s_logFilePath = string.Empty;
    private static bool s_initialized;
    private static bool s_failedPermanently;

    public static string LogFilePath
    {
        get
        {
            lock (Sync)
                return s_logFilePath;
        }
    }

    public static void Initialize(string prefix, string? logDirOverride = null)
    {
        lock (Sync)
        {
            if (s_initialized && string.IsNullOrEmpty(logDirOverride))
                return;

            s_prefix = SanitizeName(prefix);
            s_failedPermanently = false;

            if (!string.IsNullOrEmpty(logDirOverride))
            {
                s_writer?.Dispose();
                s_writer = null;
                s_initialized = false;
            }

            EnsureWriterLocked(logDirOverride);
        }
    }

    public static void Info(string component, string message) => Write("INF", component, message);

    public static void Warn(string component, string message) => Write("WRN", component, message);

    public static void Error(string component, string message, Exception? ex = null)
    {
        string full = ex is null ? message : $"{message} | {ex}";
        Write("ERR", component, full);
    }

    public static void Write(string level, string component, string message)
    {
        try
        {
            string line = FormatLine(level, component, message);

            if (OperatingSystem.IsWindows())
                OutputDebugStringW(line + "\n");

            lock (Sync)
            {
                if (!s_initialized && !s_failedPermanently)
                    EnsureWriterLocked(logDirOverride: null);

                s_writer?.WriteLine(line);
            }
        }
        catch
        {
            // Logging must never crash Frame Server or the desktop app.
        }
    }

    internal static string FormatLine(string level, string component, string message)
    {
        DateTime now = DateTime.Now;
        int pid = Environment.ProcessId;
        int tid = Environment.CurrentManagedThreadId;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{now:yyyy-MM-dd HH:mm:ss.ffff} [{level}] [PID:{pid} TID:{tid}] [{component}] {message}"
        );
    }

    private static void EnsureWriterLocked(string? logDirOverride)
    {
        s_initialized = true;
        int pid = Environment.ProcessId;
        string procName = GetProcessShortName();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string fileName = $"{s_prefix}-{procName}-{pid}-{stamp}.log";

        string[] candidateDirs =
            !string.IsNullOrEmpty(logDirOverride) ? [logDirOverride]
            : OperatingSystem.IsWindows()
                ? [VirtualCamProtocol.LogsDir, Path.Combine(Path.GetTempPath(), "SlabCam", "logs")]
            :
            [
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".local",
                    "state",
                    "slabcam",
                    "logs"
                ),
                Path.Combine(Path.GetTempPath(), "slabcam-logs"),
            ];

        foreach (string dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, fileName);
                var fs = new FileStream(
                    path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete
                );
                s_writer = new StreamWriter(
                    fs,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
                )
                {
                    AutoFlush = true,
                };
                s_logFilePath = path;
                WriteStartupBannerLocked(procName, pid, path);
                return;
            }
            catch
            {
                // Try next fallback directory.
            }
        }

        s_failedPermanently = true;
    }

    private static void WriteStartupBannerLocked(string procName, int pid, string path)
    {
        if (s_writer is null)
            return;

        s_writer.WriteLine(
            FormatLine("INF", "DiagLog", $"=== SlabCam Diagnostic Log Started ({s_prefix}) ===")
        );
        s_writer.WriteLine(
            FormatLine(
                "INF",
                "DiagLog",
                $"Process={procName} PID={pid} 64Bit={Environment.Is64BitProcess} User={Environment.UserDomainName}\\{Environment.UserName} OS={Environment.OSVersion}"
            )
        );
        s_writer.WriteLine(
            FormatLine(
                "INF",
                "DiagLog",
                $"ProcessPath={Environment.ProcessPath ?? "<null>"} BaseDir={AppContext.BaseDirectory}"
            )
        );
        s_writer.WriteLine(
            FormatLine(
                "INF",
                "DiagLog",
                $"LogFile={path} SharedFramePath={VirtualCamProtocol.SharedFramePath} InstalledDllPath={VirtualCamProtocol.InstalledDllPath}"
            )
        );
    }

    private static string GetProcessShortName()
    {
        try
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
                return SanitizeName(Path.GetFileNameWithoutExtension(path));
        }
        catch { }
        return "proc";
    }

    private static string SanitizeName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "proc";

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(ch);
        }
        return sb.Length > 0 ? sb.ToString() : "proc";
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void OutputDebugStringW(string lpOutputString);
}
