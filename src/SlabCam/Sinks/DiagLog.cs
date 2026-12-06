using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SlabCam.Sinks;

/// <summary>
/// Thread-safe, zero-dependency, per-process diagnostic logger shared between
/// <c>slabcam</c> and <c>SlabCam.VirtualCam.dll</c> (running inside Windows Camera Frame Server
/// <c>svchost.exe</c> as <c>LOCAL SERVICE</c> or inside consumer apps).
/// Writes auto-flushed rotating log files to <c>C:\ProgramData\SlabCam\logs\</c> on Windows
/// (falling back to <c>%TEMP%\SlabCam\logs\</c>) or <c>$XDG_STATE_HOME/slabcam/logs/</c> on Linux,
/// and mirrors to <c>OutputDebugStringW</c> on Windows. Disabled by default under test hosts
/// unless an explicit override directory is passed. Never throws.
/// </summary>
public static partial class DiagLog
{
    private const int MaxLogFilesPerPrefix = 15;
    private static readonly Lock Sync = new();
    private static readonly bool DisabledByDefault = IsLoggingDisabledByDefault();
    private static StreamWriter? s_writer;
    private static string s_prefix = "slabcam";
    private static string s_logFilePath = string.Empty;
    private static bool s_initialized;
    private static bool s_failedPermanently;
    private static bool s_allowWhenDisabled;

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
            bool hasOverride = !string.IsNullOrWhiteSpace(logDirOverride);
            if (DisabledByDefault && !hasOverride && !s_allowWhenDisabled)
                return;

            if (s_initialized && !hasOverride)
                return;

            s_prefix = SanitizeName(prefix);
            s_failedPermanently = false;
            if (hasOverride)
                s_allowWhenDisabled = true;

            if (hasOverride)
            {
                s_writer?.Dispose();
                s_writer = null;
                s_initialized = false;
            }

            EnsureWriterLocked(logDirOverride);
        }
    }

    internal static void ResetForTests()
    {
        lock (Sync)
        {
            s_writer?.Dispose();
            s_writer = null;
            s_logFilePath = string.Empty;
            s_initialized = false;
            s_failedPermanently = false;
            s_allowWhenDisabled = false;
            s_prefix = "slabcam";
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
            if (DisabledByDefault && !s_allowWhenDisabled)
                return;

            string line = FormatLine(level, component, message);

            if (OperatingSystem.IsWindows())
                OutputDebugStringW(line + "\n");

            lock (Sync)
            {
                if (DisabledByDefault && !s_allowWhenDisabled)
                    return;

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
            !string.IsNullOrWhiteSpace(logDirOverride) ? [logDirOverride]
            : OperatingSystem.IsWindows()
                ? [VirtualCamProtocol.LogsDir, Path.Combine(Path.GetTempPath(), "SlabCam", "logs")]
            : [ResolveLinuxLogDir(), Path.Combine(Path.GetTempPath(), "slabcam-logs")];

        foreach (string dir in candidateDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            try
            {
                Directory.CreateDirectory(dir);
                PruneOldLogs(dir, $"{s_prefix}-*.log");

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

    private static string ResolveLinuxLogDir()
    {
        string? xdgState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrWhiteSpace(xdgState))
            return Path.Combine(xdgState, "slabcam", "logs");

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home)
            ? string.Empty
            : Path.Combine(home, ".local", "state", "slabcam", "logs");
    }

    private static void PruneOldLogs(string logDir, string pattern)
    {
        try
        {
            FileInfo[] files = new DirectoryInfo(logDir)
                .GetFiles(pattern)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToArray();

            for (int i = MaxLogFilesPerPrefix - 1; i < files.Length; i++)
                files[i].Delete();
        }
        catch
        {
            // Best-effort pruning only.
        }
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

    private static bool IsLoggingDisabledByDefault()
    {
        if (
            string.Equals(
                Environment.GetEnvironmentVariable("SLABCAM_DISABLE_LOG"),
                "1",
                StringComparison.Ordinal
            )
        )
            return true;

        return AppDomain.CurrentDomain.FriendlyName.Contains(
            "testhost",
            StringComparison.OrdinalIgnoreCase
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
