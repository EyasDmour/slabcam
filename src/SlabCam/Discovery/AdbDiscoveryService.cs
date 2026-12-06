using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using SlabCam.Models;
using SlabCam.Platform;
using SlabCam.Sinks;

namespace SlabCam.Discovery;

public interface IAdbDiscoveryService
{
    Task<string> GetScrcpyVersionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(string serial, CancellationToken ct = default);
}

public sealed partial class AdbDiscoveryService : IAdbDiscoveryService
{
    [GeneratedRegex(@"scrcpy\s+([0-9]+\.[0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\bmodel:([^\s]+)")]
    private static partial Regex ModelRegex();

    [GeneratedRegex(@"--camera-id=([^\s]+)\s+\(([^,]+),\s*([0-9]+x[0-9]+)([^)]*)\)")]
    private static partial Regex CameraRegex();

    [GeneratedRegex(@"zoom-range=\[([0-9.]+),\s*([0-9.]+)\]")]
    private static partial Regex ZoomRangeRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public async Task<string> GetScrcpyVersionAsync(CancellationToken ct = default)
    {
        string scrcpyBin = ToolPaths.FindBundledTool("scrcpy");
        if (string.IsNullOrEmpty(scrcpyBin))
            return "5.0.1";

        string output = await RunCommandCaptureAsync(scrcpyBin, ["--version"], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        Match m = VersionRegex().Match(output);
        return m.Success ? m.Groups[1].Value : "5.0.1";
    }

    public async Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
    {
        string adbBin = ToolPaths.FindBundledTool("adb");
        if (string.IsNullOrEmpty(adbBin))
            throw new FileNotFoundException("Missing required tool: adb");

        // Cold-starting the ADB server daemon on Windows can take 5+ seconds on first launch.
        long t0 = Stopwatch.GetTimestamp();
        string output = await RunCommandCaptureAsync(adbBin, ["devices", "-l"], TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        IReadOnlyList<DeviceInfo> devices = ParseDevicesOutput(output);
        DiagLog.Info("AdbDiscovery", string.Create(CultureInfo.InvariantCulture,
            $"adb devices -l found {devices.Count} device(s) in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms"));
        return devices;
    }

    public async Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(string serial, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return [];

        string scrcpyBin = ToolPaths.FindBundledTool("scrcpy");
        if (string.IsNullOrEmpty(scrcpyBin))
            return [];

        long t0 = Stopwatch.GetTimestamp();
        string output = await RunCommandCaptureAsync(
            scrcpyBin,
            [$"--serial={serial}", "--list-cameras"],
            TimeSpan.FromSeconds(10),
            ct).ConfigureAwait(false);

        IReadOnlyList<CameraInfo> cameras = ParseCamerasOutput(output);
        DiagLog.Info("AdbDiscovery", string.Create(CultureInfo.InvariantCulture,
            $"scrcpy --list-cameras ({serial}) found {cameras.Count} camera(s) in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms"));
        return cameras;
    }

    public static IReadOnlyList<DeviceInfo> ParseDevicesOutput(string output, Func<string, string>? localizeTransport = null)
    {
        List<DeviceInfo> result = [];
        foreach (string rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.Ordinal))
                continue;

            string[] cols = WhitespaceRegex().Split(line);
            if (cols.Length < 2)
                continue;

            string serial = cols[0];
            string state = cols[1];
            Match mm = ModelRegex().Match(line);
            string model = (mm.Success ? mm.Groups[1].Value : serial).Replace('_', ' ');
            bool wireless = serial.Contains("._adb-tls-connect.", StringComparison.Ordinal) || serial.Contains(':');
            string rawTransport = wireless ? "Wi-Fi" : "USB";
            string transport = localizeTransport is not null ? localizeTransport(rawTransport) : rawTransport;
            string label = state == "device"
                ? $"{model} ({transport})"
                : $"{model} ({transport} - {state})";

            result.Add(new DeviceInfo(serial, state, model, wireless, label));
        }

        return result;
    }

    public static IReadOnlyList<CameraInfo> ParseCamerasOutput(string output, Func<string, string>? localizeFacing = null)
    {
        List<CameraInfo> result = [];
        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match cm = CameraRegex().Match(line);
            if (!cm.Success)
                continue;

            string id = cm.Groups[1].Value;
            string facing = cm.Groups[2].Value.Trim();
            string maxRes = cm.Groups[3].Value;
            string rest = cm.Groups[4].Value;

            double zMin = 1.0;
            double zMax = 10.0;
            Match zm = ZoomRangeRegex().Match(rest);
            if (zm.Success &&
                double.TryParse(zm.Groups[1].Value, CultureInfo.InvariantCulture, out double parsedMin) &&
                double.TryParse(zm.Groups[2].Value, CultureInfo.InvariantCulture, out double parsedMax))
            {
                zMin = parsedMin;
                zMax = parsedMax;
            }

            string facingText = localizeFacing is not null ? localizeFacing(facing) : facing switch
            {
                "back" => "Back",
                "front" => "Front",
                "external" => "External",
                _ => facing,
            };

            string label = $"#{id} · {facingText} ({maxRes})";
            result.Add(new CameraInfo(id, facing, maxRes, zMin, zMax, label));
        }

        return result;
    }

    private static async Task<string> RunCommandCaptureAsync(
        string exePath,
        string[] args,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ProcessStartInfo psi = ToolPaths.CreateStartInfo(exePath, args);
        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return string.Empty;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return string.IsNullOrEmpty(stderr) ? stdout : $"{stdout}\n{stderr}";
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            if (!ct.IsCancellationRequested)
            {
                DiagLog.Warn("AdbDiscovery", string.Create(CultureInfo.InvariantCulture,
                    $"Command timed out after {timeout.TotalSeconds:F1}s: {Path.GetFileName(exePath)} {string.Join(' ', args)}"));
            }
            throw;
        }
        catch (Exception ex)
        {
            TryKill(proc);
            DiagLog.Warn("AdbDiscovery", $"Command failed ({Path.GetFileName(exePath)} {string.Join(' ', args)}): {ex.Message}");
            return string.Empty;
        }
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
