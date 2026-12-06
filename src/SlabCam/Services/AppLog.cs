using System.Globalization;
using System.Text;

namespace SlabCam.Services;

/// <summary>
/// Thread-safe rotating diagnostic logger writing live session telemetry to ~/.local/state/slabcam/logs/ on Linux
/// (or %LOCALAPPDATA%/SlabCam/logs/ elsewhere). Disabled automatically under test hosts.
/// </summary>
public static class AppLog
{
    private const int MaxLogFiles = 15;
    private static readonly object Gate = new();
    private static readonly bool Disabled = IsLoggingDisabled();
    private static StreamWriter? _writer;
    private static bool _initialized;

    public static string LogFilePath { get; private set; } = string.Empty;

    public static void Info(string tag, string message) => Write("INF", tag, message);

    public static void Warn(string tag, string message) => Write("WRN", tag, message);

    public static void Error(string tag, string message, Exception? ex = null)
    {
        string text = ex is null ? message : $"{message} | {ex}";
        Write("ERR", tag, text);
    }

    private static void Write(string level, string tag, string message)
    {
        if (Disabled)
            return;

        string timestamp = DateTime.Now.ToString(
            "yyyy-MM-dd HH:mm:ss.ffff",
            CultureInfo.InvariantCulture
        );
        int tid = Environment.CurrentManagedThreadId;
        int pid = Environment.ProcessId;
        string line = $"{timestamp} [{level}] [PID:{pid} TID:{tid}] [{tag}] {message}";

        lock (Gate)
        {
            EnsureInitializedLocked();
            try
            {
                _writer?.WriteLine(line);
            }
            catch
            {
                // Logging must never disrupt runtime execution.
            }
        }
    }

    private static void EnsureInitializedLocked()
    {
        if (_initialized)
            return;
        _initialized = true;

        try
        {
            string logDir = ResolveLogDirectory();
            Directory.CreateDirectory(logDir);
            PruneOldLogs(logDir);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string path = Path.Combine(logDir, $"app-{Environment.ProcessId}-{stamp}.log");
            var stream = new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite
            );
            _writer = new StreamWriter(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            )
            {
                AutoFlush = true,
            };
            LogFilePath = path;
        }
        catch
        {
            _writer = null;
            LogFilePath = string.Empty;
        }
    }

    private static string ResolveLogDirectory()
    {
        if (OperatingSystem.IsLinux())
        {
            string? xdgState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            if (!string.IsNullOrWhiteSpace(xdgState))
                return Path.Combine(xdgState, "slabcam", "logs");

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".local", "state", "slabcam", "logs");
        }

        string localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData
        );
        return Path.Combine(localAppData, "SlabCam", "logs");
    }

    private static void PruneOldLogs(string logDir)
    {
        try
        {
            FileInfo[] files = new DirectoryInfo(logDir)
                .GetFiles("app-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToArray();

            for (int i = MaxLogFiles - 1; i < files.Length; i++)
                files[i].Delete();
        }
        catch
        {
            // Best-effort pruning only.
        }
    }

    private static bool IsLoggingDisabled()
    {
        if (
            string.Equals(
                Environment.GetEnvironmentVariable("SLABCAM_DISABLE_LOG"),
                "1",
                StringComparison.Ordinal
            )
        )
            return true;

        string domainName = AppDomain.CurrentDomain.FriendlyName;
        return domainName.Contains("testhost", StringComparison.OrdinalIgnoreCase);
    }
}
