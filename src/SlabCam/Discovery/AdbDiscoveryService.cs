using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using SlabCam.Models;
using SlabCam.Platform;

namespace SlabCam.Discovery;

public interface IAdbDiscoveryService
{
    Task<string> GetScrcpyVersionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(string serial, CancellationToken ct = default);
    Task<IReadOnlyList<MdnsService>> ListMdnsServicesAsync(CancellationToken ct = default);

    /// <summary>Pairs with a phone's pairing service; adb then connects to it by itself.</summary>
    Task<(bool Paired, string Message)> PairAsync(
        string address,
        string secret,
        CancellationToken ct = default
    );
}

public sealed partial class AdbDiscoveryService : IAdbDiscoveryService
{
    [GeneratedRegex(@"scrcpy\s+([0-9]+\.[0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\bmodel:([^\s]+)")]
    private static partial Regex ModelRegex();

    [GeneratedRegex(@"--camera-id=([^\s]+)\s+\(([^,]+),\s*([0-9]+x[0-9]+)([^)]*)\)")]
    private static partial Regex CameraRegex();

    // "<instance>  <type>  <ip:port>"; instance names may contain spaces, types never do.
    [GeneratedRegex(
        @"^(?<name>\S.*?)\s+(?<type>_adb[\w-]*\._tcp)\.?\s+(?<address>\S+)\s*$",
        RegexOptions.Multiline
    )]
    private static partial Regex MdnsServiceRegex();

    [GeneratedRegex(@"^(?:error|failed):\s*", RegexOptions.IgnoreCase)]
    private static partial Regex AdbErrorPrefixRegex();

    [GeneratedRegex(@"zoom-range=\[([0-9.]+),\s*([0-9.]+)\]")]
    private static partial Regex ZoomRangeRegex();

    [GeneratedRegex(@"fps=[\[\{]([^\]\}]+)[\]\}]")]
    private static partial Regex FpsListRegex();

    [GeneratedRegex(@"^\s*-\s*([0-9]+)x([0-9]+)(?:\s*\(fps=[\[\{]([^\]\}]+)[\]\}]\))?\s*$")]
    private static partial Regex SizeEntryRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public async Task<string> GetScrcpyVersionAsync(CancellationToken ct = default)
    {
        string scrcpyBin = ToolPaths.FindBundledTool("scrcpy");
        if (string.IsNullOrEmpty(scrcpyBin))
            return "5.0.1";

        string output = await RunCommandCaptureAsync(
                scrcpyBin,
                ["--version"],
                TimeSpan.FromSeconds(6),
                ct
            )
            .ConfigureAwait(false);
        Match m = VersionRegex().Match(output);
        return m.Success ? m.Groups[1].Value : "5.0.1";
    }

    public async Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
    {
        string adbBin = ToolPaths.FindBundledTool("adb");
        if (string.IsNullOrEmpty(adbBin))
            throw new FileNotFoundException("Missing required tool: adb");

        long t0 = Stopwatch.GetTimestamp();
        string output = await RunCommandCaptureAsync(
                adbBin,
                ["devices", "-l"],
                TimeSpan.FromSeconds(15),
                ct
            )
            .ConfigureAwait(false);
        IReadOnlyList<DeviceInfo> devices = ParseDevicesOutput(output);
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"adb devices -l found {devices.Count} device(s) in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms"
        );
        return devices;
    }

    public async Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(
        string serial,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(serial))
            return [];

        string scrcpyBin = ToolPaths.FindBundledTool("scrcpy");
        if (string.IsNullOrEmpty(scrcpyBin))
            return [];

        long t0 = Stopwatch.GetTimestamp();
        string output = await RunCommandCaptureAsync(
                scrcpyBin,
                [$"--serial={serial}", "--list-camera-sizes"],
                TimeSpan.FromSeconds(10),
                ct
            )
            .ConfigureAwait(false);

        IReadOnlyList<CameraInfo> cameras = ParseCamerasOutput(output);
        if (cameras.Count == 0)
        {
            string fallbackOut = await RunCommandCaptureAsync(
                    scrcpyBin,
                    [$"--serial={serial}", "--list-cameras"],
                    TimeSpan.FromSeconds(10),
                    ct
                )
                .ConfigureAwait(false);
            cameras = ParseCamerasOutput(fallbackOut);
        }

        int totalSizes = cameras.Sum(c => c.SupportedSizes?.Count ?? 0);
        int totalHs = cameras.Sum(c => c.HighSpeedModes?.Count ?? 0);
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"scrcpy --list-camera-sizes ({serial}) found {cameras.Count} camera(s), {totalSizes} size(s), {totalHs} high-speed mode(s) in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms"
        );
        return cameras;
    }

    public async Task<IReadOnlyList<MdnsService>> ListMdnsServicesAsync(
        CancellationToken ct = default
    ) => ParseMdnsServices(await RunAdbAsync(["mdns", "services"], TimeSpan.FromSeconds(5), ct));

    public async Task<(bool Paired, string Message)> PairAsync(
        string address,
        string secret,
        CancellationToken ct = default
    ) =>
        ParsePairOutput(await RunAdbAsync(["pair", address, secret], TimeSpan.FromSeconds(30), ct));

    /// <summary>Whether <c>adb pair</c> succeeded, and its last line without adb's error prefix.</summary>
    public static (bool Paired, string Message) ParsePairOutput(string output)
    {
        string lastLine = output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()
            ?? string.Empty;
        return (
            output.Contains("Successfully paired", StringComparison.Ordinal),
            AdbErrorPrefixRegex().Replace(lastLine, string.Empty).TrimEnd('.')
        );
    }

    public static IReadOnlyList<MdnsService> ParseMdnsServices(string output) =>
        [
            .. MdnsServiceRegex()
                .Matches(output)
                .Select(m => new MdnsService(
                    m.Groups["name"].Value,
                    m.Groups["type"].Value,
                    m.Groups["address"].Value
                )),
        ];

    // A timeout reads as no output: the phone didn't answer.
    private static async Task<string> RunAdbAsync(
        string[] args,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        string adbBin = ToolPaths.FindBundledTool("adb");
        if (string.IsNullOrEmpty(adbBin))
            throw new FileNotFoundException("Missing required tool: adb");
        try
        {
            return await RunCommandCaptureAsync(adbBin, args, timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return string.Empty;
        }
    }

    public static IReadOnlyList<DeviceInfo> ParseDevicesOutput(
        string output,
        Func<string, string>? localizeTransport = null
    )
    {
        List<DeviceInfo> result = [];
        foreach (
            string rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        )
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
            bool wireless =
                serial.Contains("._adb-tls-connect.", StringComparison.Ordinal)
                || serial.Contains(':');
            string rawTransport = wireless ? "Wi-Fi" : "USB";
            string transport = localizeTransport is not null
                ? localizeTransport(rawTransport)
                : rawTransport;
            string label =
                state == "device" ? $"{model} ({transport})" : $"{model} ({transport} - {state})";

            result.Add(new DeviceInfo(serial, state, model, wireless, label));
        }

        return result;
    }

    public static IReadOnlyList<CameraInfo> ParseCamerasOutput(
        string output,
        Func<string, string>? localizeFacing = null
    )
    {
        List<CameraInfo> result = [];

        string? curId = null;
        string curFacing = string.Empty;
        string curMaxRes = string.Empty;
        double curZMin = 1.0;
        double curZMax = 10.0;
        string curLabel = string.Empty;
        List<int>? curSupportedFps = null;
        List<FrameDimensions>? curSizes = null;
        Dictionary<FrameDimensions, HashSet<int>>? curHsModes = null;
        bool inHighSpeedSection = false;

        void FlushCurrent()
        {
            if (curId is null)
                return;

            IReadOnlyList<FrameDimensions>? sizes = curSizes is { Count: > 0 }
                ? curSizes
                    .Distinct()
                    .OrderByDescending(s => (long)s.Width * s.Height)
                    .ThenByDescending(s => s.Width)
                    .ToArray()
                : null;

            IReadOnlyList<HighSpeedCameraMode>? hsModes = curHsModes is { Count: > 0 }
                ? curHsModes
                    .Select(kvp => new HighSpeedCameraMode(kvp.Key, kvp.Value.Order().ToArray()))
                    .OrderByDescending(m => (long)m.Size.Width * m.Size.Height)
                    .ThenByDescending(m => m.Size.Width)
                    .ToArray()
                : null;

            IReadOnlyList<int>? fps = curSupportedFps is { Count: > 0 }
                ? curSupportedFps.Distinct().Order().ToArray()
                : null;

            result.Add(
                new CameraInfo(
                    curId,
                    curFacing,
                    curMaxRes,
                    curZMin,
                    curZMax,
                    curLabel,
                    sizes,
                    hsModes,
                    fps
                )
            );
            curId = null;
            curSupportedFps = null;
            curSizes = null;
            curHsModes = null;
            inHighSpeedSection = false;
        }

        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Match cm = CameraRegex().Match(line);
            if (cm.Success)
            {
                FlushCurrent();

                curId = cm.Groups[1].Value;
                curFacing = cm.Groups[2].Value.Trim();
                curMaxRes = cm.Groups[3].Value;
                string rest = cm.Groups[4].Value;

                curZMin = 1.0;
                curZMax = 10.0;
                Match zm = ZoomRangeRegex().Match(rest);
                if (
                    zm.Success
                    && double.TryParse(
                        zm.Groups[1].Value,
                        CultureInfo.InvariantCulture,
                        out double parsedMin
                    )
                    && double.TryParse(
                        zm.Groups[2].Value,
                        CultureInfo.InvariantCulture,
                        out double parsedMax
                    )
                )
                {
                    curZMin = parsedMin;
                    curZMax = parsedMax;
                }

                Match fm = FpsListRegex().Match(rest);
                if (fm.Success)
                    curSupportedFps = ParseIntList(fm.Groups[1].Value);

                string facingText = localizeFacing is not null
                    ? localizeFacing(curFacing)
                    : curFacing switch
                    {
                        "back" => "Back",
                        "front" => "Front",
                        "external" => "External",
                        _ => curFacing,
                    };

                curLabel = $"#{curId} · {facingText} ({curMaxRes})";
                inHighSpeedSection = false;
                continue;
            }

            if (curId is null)
                continue;

            if (line.Contains("High speed capture", StringComparison.OrdinalIgnoreCase))
            {
                inHighSpeedSection = true;
                continue;
            }

            Match sm = SizeEntryRegex().Match(line);
            if (
                sm.Success
                && int.TryParse(sm.Groups[1].Value, CultureInfo.InvariantCulture, out int w)
                && int.TryParse(sm.Groups[2].Value, CultureInfo.InvariantCulture, out int h)
            )
            {
                var dims = new FrameDimensions(w, h);
                if (!dims.IsValid)
                    continue;

                if (inHighSpeedSection || sm.Groups[3].Success)
                {
                    List<int> modeFps = sm.Groups[3].Success
                        ? ParseIntList(sm.Groups[3].Value)
                        : [];
                    curHsModes ??= new Dictionary<FrameDimensions, HashSet<int>>();
                    if (!curHsModes.TryGetValue(dims, out HashSet<int>? set))
                    {
                        set = [];
                        curHsModes[dims] = set;
                    }
                    foreach (int f in modeFps)
                        set.Add(f);
                }
                else
                {
                    curSizes ??= [];
                    curSizes.Add(dims);
                }
            }
        }

        FlushCurrent();
        return result;
    }

    private static List<int> ParseIntList(string csv)
    {
        List<int> list = [];
        foreach (string part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (
                int.TryParse(
                    part.Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int val
                )
                && val > 0
            )
                list.Add(val);
        }
        return list;
    }

    private static async Task<string> RunCommandCaptureAsync(
        string exePath,
        string[] args,
        TimeSpan timeout,
        CancellationToken ct
    )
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
                string warning = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Command timed out after {timeout.TotalSeconds:F1}s: {Path.GetFileName(exePath)} {string.Join(' ', args)}"
                );
            }
            throw;
        }
        catch (Exception ex)
        {
            TryKill(proc);
            string warning =
                $"Command failed ({Path.GetFileName(exePath)} {string.Join(' ', args)}): {ex.Message}";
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
