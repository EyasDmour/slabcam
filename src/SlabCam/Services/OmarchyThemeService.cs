using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace SlabCam.Services;

public sealed record ThemePalette(
    Color Accent,
    Color AccentForeground,
    Color Background,
    Color Surface,
    Color Foreground,
    Color Muted,
    Color Selection,
    Color Red,
    Color Green,
    bool IsLight,
    int Radius
)
{
    public static ThemePalette Fallback { get; } =
        new(
            Accent: Color.Parse("#FFD60A"),
            AccentForeground: Colors.Black,
            Background: Color.Parse("#0e0e10"),
            Surface: Color.Parse("#141418"),
            Foreground: Color.Parse("#e6e6e9"),
            Muted: Color.Parse("#8f8fa0"),
            Selection: Color.Parse("#3a3a40"),
            Red: Color.Parse("#f7768e"),
            Green: Color.Parse("#9ece6a"),
            IsLight: false,
            Radius: 4
        );
}

public sealed partial class OmarchyThemeService : IDisposable
{
    [GeneratedRegex(@"^\s*([a-z0-9_]+)\s*=\s*([""']?)(#[0-9a-fA-F]{6}|light|dark)\2\s*(#.*)?$")]
    private static partial Regex TomlEntryRegex();

    private static readonly string[][] KeyAliases =
    [
        ["background", "bg", "color0"],
        ["foreground", "fg", "color7"],
        ["red", "color1"],
        ["green", "color2"],
        ["yellow", "color3"],
        ["blue", "color4"],
        ["magenta", "color5", "purple"],
        ["cyan", "color6"],
        ["muted", "color8", "dark_foreground"],
        ["selection", "selection_background", "color8", "background"],
        ["orange", "yellow"],
    ];

    private readonly string _directory;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly CancellationTokenSource _cts = new();
    private Timer? _debounceTimer;
    private int _radius;
    private int _roundingInFlight;
    private int _roundingAgain;
    private int _disposed;
    private readonly string? _hyprctlPath;

    public OmarchyThemeService(string? directory = null)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _directory = string.IsNullOrEmpty(directory)
            ? Path.Combine(home, ".local", "state", "omarchy", "current")
            : directory;

        string? hyprSig = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        if (
            string.IsNullOrEmpty(directory)
            && !string.IsNullOrEmpty(hyprSig)
            && OperatingSystem.IsLinux()
        )
        {
            _hyprctlPath = SlabCam.Platform.ToolPaths.FindBundledTool("hyprctl");
            string? xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!string.IsNullOrEmpty(xdgRuntime))
            {
                string sockPath = Path.Combine(xdgRuntime, "hypr", hyprSig, ".socket2.sock");
                _ = Task.Run(() => ListenHyprlandEventsAsync(sockPath, _cts.Token));
            }
        }
    }

    public ThemePalette Current { get; private set; } = ThemePalette.Fallback;

    public event Action<ThemePalette>? PaletteChanged;

    public void Start()
    {
        ReloadTheme();
        _ = RefreshRoundingAsync();
    }

    public static ThemePalette ReadThemeColors(string path, int radius = 0)
    {
        if (!File.Exists(path))
            return ThemePalette.Fallback with { Radius = radius };

        Dictionary<string, Color> parsed = new(StringComparer.Ordinal);
        Dictionary<string, string> modes = new(StringComparer.Ordinal);

        try
        {
            foreach (string rawLine in File.ReadLines(path))
            {
                Match m = TomlEntryRegex().Match(rawLine.Trim());
                if (!m.Success)
                    continue;
                string key = m.Groups[1].Value;
                string val = m.Groups[3].Value;
                if (val.StartsWith('#'))
                    parsed[key] = Color.Parse(val);
                else
                    modes[key] = val;
            }
        }
        catch
        {
            return ThemePalette.Fallback with { Radius = radius };
        }

        foreach (string[] group in KeyAliases)
        {
            string canonical = group[0];
            if (parsed.ContainsKey(canonical))
                continue;
            foreach (string alias in group.Skip(1))
            {
                if (parsed.TryGetValue(alias, out Color c))
                {
                    parsed[canonical] = c;
                    break;
                }
            }
        }

        string mode = modes.GetValueOrDefault("mode")
            ?? modes.GetValueOrDefault("theme_type")
            ?? string.Empty;
        string? folder = Path.GetDirectoryName(path);
        if (
            string.IsNullOrEmpty(mode)
            && !string.IsNullOrEmpty(folder)
            && File.Exists(Path.Combine(folder, "light.mode"))
        )
            mode = "light";

        Color bg = parsed.GetValueOrDefault("background", ThemePalette.Fallback.Background);
        if (string.IsNullOrEmpty(mode) && parsed.ContainsKey("background"))
            mode = (bg.R + bg.G + bg.B) > 382 ? "light" : "dark";

        bool isLight = mode == "light";
        Color accent = parsed.GetValueOrDefault("accent", ThemePalette.Fallback.Accent);
        Color accentFg = Luminance(accent) > 0.179 ? Colors.Black : Colors.White;
        Color fg = parsed.GetValueOrDefault("foreground", ThemePalette.Fallback.Foreground);
        Color surface = parsed.TryGetValue("lighter_background", out Color lb)
            ? lb
            : Blend(bg, isLight ? Colors.Black : Colors.White, 0.05);

        return new ThemePalette(
            Accent: accent,
            AccentForeground: accentFg,
            Background: bg,
            Surface: surface,
            Foreground: fg,
            Muted: parsed.GetValueOrDefault("muted", ThemePalette.Fallback.Muted),
            Selection: parsed.GetValueOrDefault("selection", ThemePalette.Fallback.Selection),
            Red: parsed.GetValueOrDefault("red", ThemePalette.Fallback.Red),
            Green: parsed.GetValueOrDefault("green", ThemePalette.Fallback.Green),
            IsLight: isLight,
            Radius: radius
        );
    }

    public static void ApplyToApplication(Application app, ThemePalette palette)
    {
        app.RequestedThemeVariant = palette.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        IResourceDictionary res = app.Resources;
        res["ThemeAccentColor"] = palette.Accent;
        res["ThemeAccentBrush"] = new SolidColorBrush(palette.Accent);
        res["ThemeAccentForegroundBrush"] = new SolidColorBrush(palette.AccentForeground);
        res["ThemeBackgroundBrush"] = new SolidColorBrush(palette.Background);
        res["ThemeSurfaceBrush"] = new SolidColorBrush(palette.Surface);
        res["ThemeForegroundBrush"] = new SolidColorBrush(palette.Foreground);
        res["ThemeMutedBrush"] = new SolidColorBrush(palette.Muted);
        res["ThemeSelectionBrush"] = new SolidColorBrush(palette.Selection);
        res["ThemeRedBrush"] = new SolidColorBrush(palette.Red);
        res["ThemeGreenBrush"] = new SolidColorBrush(palette.Green);
        res["ThemeCornerRadius"] = new CornerRadius(Math.Max(0, palette.Radius));
        res["ThemeBadgeCornerRadius"] = new CornerRadius(Math.Clamp(palette.Radius, 0, 6));

        // Feed FluentTheme accent brush keys cleanly.
        res["SystemAccentColor"] = palette.Accent;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        _cts.Dispose();
        _debounceTimer?.Dispose();
        ClearWatchers();
    }

    private void ReloadTheme()
    {
        ArmWatchers();
        string colorsPath = Path.Combine(_directory, "theme", "colors.toml");
        ThemePalette next = ReadThemeColors(colorsPath, _radius);
        if (next == Current)
            return;

        Current = next;
        PaletteChanged?.Invoke(next);
        if (Application.Current is { } app)
            Dispatcher.UIThread.Post(() => ApplyToApplication(app, next));
    }

    private void ArmWatchers()
    {
        ClearWatchers();
        string[] candidates = [_directory, Path.Combine(_directory, "theme")];
        foreach (string dir in candidates.Distinct(StringComparer.Ordinal))
        {
            if (!Directory.Exists(dir))
                continue;
            try
            {
                var w = new FileSystemWatcher(dir)
                {
                    NotifyFilter =
                        NotifyFilters.LastWrite
                        | NotifyFilters.FileName
                        | NotifyFilters.DirectoryName,
                    EnableRaisingEvents = true,
                };
                w.Changed += OnFsEvent;
                w.Created += OnFsEvent;
                w.Renamed += (_, _) => ScheduleReload();
                _watchers.Add(w);
            }
            catch
            {
                // Best effort watching.
            }
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => ScheduleReload();

    private void ScheduleReload()
    {
        _debounceTimer ??= new Timer(_ => ReloadTheme(), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            _debounceTimer.Change(80, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    private void ClearWatchers()
    {
        foreach (FileSystemWatcher w in _watchers)
            w.Dispose();
        _watchers.Clear();
    }

    private async Task RefreshRoundingAsync()
    {
        if (string.IsNullOrEmpty(_hyprctlPath))
            return;

        if (Interlocked.Exchange(ref _roundingInFlight, 1) == 1)
        {
            Interlocked.Exchange(ref _roundingAgain, 1);
            return;
        }

        try
        {
            ProcessStartInfo psi = SlabCam.Platform.ToolPaths.CreateStartInfo(
                _hyprctlPath,
                ["-j", "getoption", "decoration:rounding"]
            );
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeoutCts.CancelAfter(500);
                string json = await proc
                    .StandardOutput.ReadToEndAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    if (
                        doc.RootElement.TryGetProperty("int", out JsonElement val)
                        && val.TryGetInt32(out int r)
                        && r >= 0
                        && r != _radius
                    )
                    {
                        _radius = r;
                        ReloadTheme();
                    }
                }
            }
        }
        catch
        {
            // Ignore hyprctl unavailability.
        }
        finally
        {
            Interlocked.Exchange(ref _roundingInFlight, 0);
            if (
                Interlocked.Exchange(ref _roundingAgain, 0) == 1
                && Volatile.Read(ref _disposed) == 0
                && !_cts.IsCancellationRequested
            )
            {
                _ = RefreshRoundingAsync();
            }
        }
    }

    private async Task ListenHyprlandEventsAsync(string socketPath, CancellationToken ct)
    {
        int backoffMs = 1000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var sock = new Socket(
                    AddressFamily.Unix,
                    SocketType.Stream,
                    ProtocolType.Unspecified
                );
                await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct)
                    .ConfigureAwait(false);
                backoffMs = 1000;
                _ = RefreshRoundingAsync();

                await using var stream = new NetworkStream(sock, ownsSocket: false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                        break;
                    if (line.StartsWith("configreloaded>>", StringComparison.Ordinal))
                        _ = RefreshRoundingAsync();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                await Task.Delay(backoffMs, ct).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, 60_000);
            }
        }
    }

    private static double Luminance(Color c)
    {
        static double Linear(double channel) =>
            channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);

        return 0.2126 * Linear(c.R / 255.0)
            + 0.7152 * Linear(c.G / 255.0)
            + 0.0722 * Linear(c.B / 255.0);
    }

    private static Color Blend(Color a, Color b, double t) =>
        Color.FromRgb(
            (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0, 255),
            (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0, 255),
            (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0, 255)
        );
}
