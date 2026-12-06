using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SlabCam.Services;
using SlabCam.Discovery;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Platform;
using SlabCam.Sinks;
using SlabCam.Streaming;

namespace SlabCam.ViewModels;

public sealed record PresetOption(string Key, string Label);
public sealed record IntOption(int Value, string Label);
public sealed record ShortcutRow(string Keys, string Description);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IAdbDiscoveryService _discovery;
    private readonly IVirtualCameraSetup _virtualSetup;
    private readonly EffectPipeline _pipeline;
    private readonly ITriggerableVideoEffect _spinEffect;
    private readonly ObamifyEffect _obamifyEffect;
    private readonly StreamSession _session;
    private readonly LocalizationService _loc;
    private readonly Action<Action> _dispatch;
    private readonly bool _autoProbe;

    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _restartDebounceCts;
    private string _scrcpyVersion = "5.0.1";
    private bool _pendingRestart;
    private bool _suppressConfigRestart;
    private int _disposed;
    private CropRect _crop = CropRect.FullFrame;

    public MainWindowViewModel(
        IAdbDiscoveryService discovery,
        IVirtualCameraSetup virtualSetup,
        EffectPipeline pipeline,
        ITriggerableVideoEffect spinEffect,
        ObamifyEffect obamifyEffect,
        LocalizationService loc,
        IVideoSink? sink = null,
        Action<Action>? dispatchToUi = null,
        bool autoProbe = true)
    {
        _discovery = discovery;
        _virtualSetup = virtualSetup;
        _pipeline = pipeline;
        _spinEffect = spinEffect;
        _obamifyEffect = obamifyEffect;
        _obamifyEffect.Strength = ObamaStrength;
        _loc = loc;
        _dispatch = dispatchToUi ?? (static a => a());
        _autoProbe = autoProbe;

        _session = new StreamSession(_pipeline, sink);
        _session.StreamStarted += OnSessionStarted;
        _session.StreamStopped += OnSessionStopped;
        _session.StreamError += OnSessionError;
        _session.LiveFpsChanged += fps => _dispatch(() => LiveFps = fps);
        _session.LiveBandwidthMbpsChanged += mbps => _dispatch(() => LiveBandwidthMbps = mbps);
        _session.ZoomSynced += z => _dispatch(() =>
        {
            if (Math.Abs(Zoom - z) > 0.01)
                SetZoomInternal(z, sendToWorker: false);
        });
        _session.PreviewFrameReady += (bgra, dims) =>
        {
            PreviewFrame?.Invoke(bgra, dims);
            if (!HasFrame)
                _dispatch(() => HasFrame = true);
        };

        _spinEffect.ActiveChanged += active => _dispatch(() => IsSpinning = active);
        _obamifyEffect.ActiveChanged += active => _dispatch(() => IsObamified = active);

        _loc.PropertyChanged += (_, _) => RebuildLocalizedOptions();

        VirtualDevice = _virtualSetup.FindVirtualDevice();
        RebuildLocalizedOptions();

        if (_autoProbe)
            _ = InitializeAsync();
    }

    public LocalizationService Loc => _loc;

    public event PreviewFrameHandler? PreviewFrame;
    public event Action? PreviewCleared;
    public event Action? QuitRequested;

    public ObservableCollection<DeviceInfo> Devices { get; } = [];
    public ObservableCollection<CameraInfo> Cameras { get; } = [];
    public ObservableCollection<PresetOption> ResolutionOptions { get; } = [];
    public ObservableCollection<IntOption> FpsOptions { get; } = [];
    public ObservableCollection<IntOption> BitrateOptions { get; } = [];
    public ObservableCollection<PresetOption> CodecOptions { get; } = [];
    public ObservableCollection<ShortcutRow> ShortcutItems { get; } = [];

    [ObservableProperty]
    public partial DeviceInfo? SelectedDevice { get; set; }

    [ObservableProperty]
    public partial CameraInfo? SelectedCamera { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStreamingOrStarting), nameof(StreamButtonText), nameof(ShowCropOverlay), nameof(StatusPillText))]
    [NotifyCanExecuteChangedFor(nameof(SpinThatShitCommand), nameof(ToggleObamifyCommand))]
    public partial bool IsStreaming { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStreamingOrStarting), nameof(StreamButtonText), nameof(ViewfinderTitle), nameof(StatusPillText))]
    public partial bool IsStarting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusPillText), nameof(ViewfinderHint))]
    public partial string VirtualDevice { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusPillText))]
    public partial int StreamWidth { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusPillText))]
    public partial int StreamHeight { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusPillText))]
    public partial double LiveFps { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusPillText))]
    public partial double LiveBandwidthMbps { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomSliderPosition), nameof(ZoomLabelText), nameof(StatusPillText), nameof(IsUwHighlighted), nameof(IsOneXHighlighted), nameof(IsTeleHighlighted))]
    public partial double Zoom { get; set; } = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomSliderPosition), nameof(HasUltrawide), nameof(IsUwHighlighted))]
    public partial double ZoomMin { get; set; } = 0.6;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomSliderPosition), nameof(HasTelephoto))]
    public partial double ZoomMax { get; set; } = 30.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTelephoto))]
    public partial string SelectedCameraFacing { get; set; } = "back";

    [ObservableProperty]
    public partial bool Torch { get; set; }

    [ObservableProperty]
    public partial bool Mirror { get; set; }

    [ObservableProperty]
    public partial bool Flip180 { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCropOverlay))]
    [NotifyCanExecuteChangedFor(nameof(SpinThatShitCommand))]
    public partial bool IsSpinning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCropOverlay), nameof(ObamifyButtonText))]
    public partial bool IsObamified { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ObamaStrengthText))]
    public partial double ObamaStrength { get; set; } = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomObamifyTarget), nameof(ObamifyTargetLabel))]
    public partial string? CustomObamifyTargetName { get; set; }

    public bool HasCustomObamifyTarget => !string.IsNullOrEmpty(CustomObamifyTargetName);

    public string ObamifyTargetLabel => _loc.Format("Target: %1", CustomObamifyTargetName ?? _loc["Obama"]);

    public string ObamaStrengthText => $"{(ObamaStrength * 100.0).ToString("F0", CultureInfo.InvariantCulture)}%";

    partial void OnObamaStrengthChanged(double value)
    {
        if (_obamifyEffect is not null)
            _obamifyEffect.Strength = value;
    }

    public void SetCustomObamifyTarget(ObamifyTarget target, string displayName)
    {
        _obamifyEffect.CustomTarget = target;
        CustomObamifyTargetName = displayName;
    }

    [RelayCommand]
    public void ResetObamifyTarget()
    {
        _obamifyEffect.CustomTarget = null;
        CustomObamifyTargetName = null;
    }

    [ObservableProperty]
    public partial bool CropLockAspect { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCropOverlay), nameof(ViewfinderTitle), nameof(ViewfinderHint))]
    public partial bool HasFrame { get; set; }

    [ObservableProperty]
    public partial bool IsHelpOpen { get; set; }

    [ObservableProperty]
    public partial bool ShowFunEffects { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLandscape))]
    public partial bool Portrait { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAspectNative), nameof(IsAspect16x9), nameof(IsAspect1x1))]
    public partial string AspectRatio { get; set; } = "16:9";

    [ObservableProperty]
    public partial PresetOption? SelectedResolution { get; set; }

    [ObservableProperty]
    public partial IntOption? SelectedFps { get; set; }

    [ObservableProperty]
    public partial IntOption? SelectedBitrate { get; set; }

    [ObservableProperty]
    public partial PresetOption? SelectedCodec { get; set; }

    public string ResolutionPreset
    {
        get => _resolutionPreset;
        set
        {
            if (_resolutionPreset == value)
                return;
            _resolutionPreset = value;
            PresetOption? match = ResolutionOptions.FirstOrDefault(x => x.Key == value);
            if (match is not null)
                SelectedResolution = match;
            OnPropertyChanged();
            ScheduleRestartIfStreaming();
        }
    }
    private string _resolutionPreset = "1080p";

    public int TargetFps
    {
        get => _targetFps;
        set
        {
            if (_targetFps == value)
                return;
            _targetFps = value;
            IntOption? match = FpsOptions.FirstOrDefault(x => x.Value == value);
            if (match is not null)
                SelectedFps = match;
            OnPropertyChanged();
            ScheduleRestartIfStreaming();
        }
    }
    private int _targetFps;

    public int BitrateMbps
    {
        get => _bitrateMbps;
        set
        {
            if (_bitrateMbps == value)
                return;
            _bitrateMbps = value;
            IntOption? match = BitrateOptions.FirstOrDefault(x => x.Value == value);
            if (match is not null)
                SelectedBitrate = match;
            OnPropertyChanged();
            ScheduleRestartIfStreaming();
        }
    }
    private int _bitrateMbps;

    public string VideoCodec
    {
        get => _videoCodec;
        set
        {
            string normalized = VideoPresets.NormalizeVideoCodec(value);
            if (_videoCodec == normalized)
                return;
            _videoCodec = normalized;
            PresetOption? match = CodecOptions.FirstOrDefault(x => x.Key == normalized);
            if (match is not null)
                SelectedCodec = match;
            OnPropertyChanged();
            ScheduleRestartIfStreaming();
        }
    }
    private string _videoCodec = "h264";

    public double CropX => _crop.X;
    public double CropY => _crop.Y;
    public double CropW => _crop.W;
    public double CropH => _crop.H;
    public bool CropActive => !_crop.IsFullFrame;

    public bool IsStreamingOrStarting => IsStreaming || IsStarting;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasUltrawide => ZoomMin < 0.98;
    public bool HasTelephoto => SelectedCameraFacing == "back" && ZoomMax >= 4.9;
    public bool ShowCropOverlay => IsStreaming && HasFrame && !IsSpinning && !IsObamified;
    public string ObamifyButtonText => IsObamified ? _loc["Un-Obamify"] : _loc["Obamify"];

    public bool IsLandscape => !Portrait;
    public bool IsAspectNative => AspectRatio == "native";
    public bool IsAspect16x9 => AspectRatio == "16:9";
    public bool IsAspect1x1 => AspectRatio == "1:1";

    public bool IsUwHighlighted => Math.Abs(Zoom - ZoomMin) < 0.08;
    public bool IsOneXHighlighted => Math.Abs(Zoom - 1.0) < 0.12;
    public bool IsTeleHighlighted => Math.Abs(Zoom - 5.0) < 0.4;

    public string StreamButtonText => IsStreaming
        ? _loc["Stop"]
        : (IsStarting ? _loc["Starting…"] : _loc["Start"]);

    public string ViewfinderTitle => IsStarting
        ? _loc["Connecting to phone camera…"]
        : _loc["SlabCam Viewfinder"];

    public string ViewfinderHint => Devices.Count == 0
        ? _loc["Connect an unlocked Android 12+ phone via USB or wireless ADB, then press Start."]
        : _loc.Format("Click and drag on the live feed to crop before streaming to %1.",
            string.IsNullOrEmpty(VirtualDevice) ? "SlabCam" : VirtualDevice);

    public string StatusPillText => IsStreaming
        ? _loc.Format("LIVE · %1×%2 · %3 fps · %4 · %5x · %6",
            StreamWidth,
            StreamHeight,
            LiveFps.ToString("F0", CultureInfo.InvariantCulture),
            FormatBandwidth(LiveBandwidthMbps),
            Zoom.ToString("F1", CultureInfo.InvariantCulture),
            VirtualDevice)
        : _loc["Starting…"];

    internal static string FormatBandwidth(double mbps)
    {
        if (!double.IsFinite(mbps) || mbps <= 0.0005)
            return "0.0 Mbps";

        return mbps < 1.0
            ? string.Create(CultureInfo.InvariantCulture, $"{mbps * 1000.0:F0} kbps")
            : string.Create(CultureInfo.InvariantCulture, $"{mbps:F1} Mbps");
    }

    public string ZoomLabelText => $"{Zoom.ToString("F2", CultureInfo.InvariantCulture)}x";

    public double ZoomSliderPosition
    {
        get
        {
            if (ZoomMax <= ZoomMin)
                return 0.0;
            double clamped = Math.Clamp(Zoom, ZoomMin, ZoomMax);
            return Math.Log(clamped / ZoomMin) / Math.Log(ZoomMax / ZoomMin);
        }
        set
        {
            if (ZoomMax <= ZoomMin)
                return;
            double z = ZoomMin * Math.Pow(ZoomMax / ZoomMin, Math.Clamp(value, 0.0, 1.0));
            SetZoomInternal(z, sendToWorker: true);
        }
    }

    public void SetZoom(double zoom) => SetZoomInternal(zoom, sendToWorker: true);

    public void SetCrop(double x, double y, double w, double h)
    {
        CropRect next = CropRect.Clamped(x, y, w, h);
        if (_crop.IsApproximatelyEqual(next))
            return;

        _crop = next;
        OnPropertyChanged(nameof(CropX));
        OnPropertyChanged(nameof(CropY));
        OnPropertyChanged(nameof(CropW));
        OnPropertyChanged(nameof(CropH));
        OnPropertyChanged(nameof(CropActive));
        PushLiveTransform();
    }

    [RelayCommand]
    public void ResetCrop() => SetCrop(0.0, 0.0, 1.0, 1.0);

    [RelayCommand]
    public async Task ToggleStreamAsync()
    {
        if (IsStreamingOrStarting)
            await StopStreamAsync();
        else
            await StartStreamAsync();
    }

    public async Task StartStreamAsync()
    {
        if (IsStreamingOrStarting)
            return;

        ErrorText = string.Empty;
        string serial = SelectedDevice?.Serial ?? string.Empty;
        if (string.IsNullOrEmpty(serial))
        {
            if (_autoProbe)
                await RefreshDevicesAsync();
            ErrorText = _loc["Connect an unlocked phone with USB debugging enabled."];
            return;
        }

        if (string.IsNullOrEmpty(ToolPaths.FindBundledTool("ffmpeg")))
        {
            ErrorText = _loc["Missing required tool: ffmpeg"];
            return;
        }

        IsStarting = true;
        DiagLog.Info("ViewModel", $"StartStreamAsync serial={serial} preset={ResolutionPreset} ar={AspectRatio} fps={TargetFps} portrait={Portrait}");
        (bool ok, string devPath, string? err) = await _virtualSetup.EnsureVirtualDeviceAsync();
        if (!IsStarting)
            return;

        if (!ok || string.IsNullOrEmpty(devPath))
        {
            IsStarting = false;
            ErrorText = err ?? "Failed to prepare virtual camera device.";
            DiagLog.Error("ViewModel", $"EnsureVirtualDeviceAsync failed: {ErrorText}");
            return;
        }

        VirtualDevice = devPath;
        PushLiveTransform();

        int mbps = BitrateMbps > 0 ? BitrateMbps : VideoPresets.AutoBitrateMbps(ResolutionPreset);
        int orient = Portrait ? (SelectedCameraFacing == "front" ? 270 : 90) : 0;
        var config = new StreamConfig(
            Serial: serial,
            ScrcpyVersion: _scrcpyVersion,
            ServerJarPath: string.Empty,
            VirtualDevice: VirtualDevice,
            CameraId: SelectedCamera?.Id ?? string.Empty,
            CameraFacing: SelectedCameraFacing,
            AspectRatio: AspectRatio,
            ResolutionPreset: ResolutionPreset,
            TargetFps: TargetFps,
            BitrateBps: mbps * 1_000_000,
            CaptureOrientation: orient,
            InitialZoom: Zoom,
            ZoomMin: ZoomMin,
            ZoomMax: ZoomMax,
            InitialTorch: Torch,
            VideoCodec: VideoCodec);

        _session.Start(config);
    }

    public async Task StopStreamAsync()
    {
        DiagLog.Info("ViewModel", $"StopStreamAsync isRunning={_session.IsRunning} pendingRestart={_pendingRestart}");
        CancelRestartDebounce();
        if (_session.IsRunning)
            await _session.StopAsync();
        else if (IsStarting || IsStreaming)
        {
            IsStarting = false;
            IsStreaming = false;
        }
    }

    [RelayCommand]
    public async Task RefreshDevicesAsync()
    {
        if (!_autoProbe)
            return;

        CancelProbe();
        _probeCts = new CancellationTokenSource();
        CancellationToken ct = _probeCts.Token;

        try
        {
            IReadOnlyList<DeviceInfo> list = await _discovery.ListDevicesAsync(ct);
            Devices.Clear();
            foreach (DeviceInfo raw in list)
            {
                string transport = _loc[raw.IsWireless ? "Wi-Fi" : "USB"];
                string label = raw.State == "device"
                    ? $"{raw.Model} ({transport})"
                    : $"{raw.Model} ({transport} - {raw.State})";
                Devices.Add(raw with { Label = label });
            }

            OnPropertyChanged(nameof(ViewfinderHint));

            DeviceInfo? current = Devices.FirstOrDefault(d =>
                SelectedDevice is not null && d.Serial == SelectedDevice.Serial && d.State == "device");
            DeviceInfo? firstReady = Devices.FirstOrDefault(d => d.State == "device");

            if (current is null && firstReady is not null)
            {
                SelectedDevice = firstReady;
            }
            else if (Devices.Count == 0 && SelectedDevice is not null)
            {
                SelectedDevice = null;
                Cameras.Clear();
            }
            else if (current is not null && Cameras.Count == 0)
            {
                await RefreshCamerasAsync(current.Serial, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (FileNotFoundException)
        {
            ErrorText = _loc["Missing required tool: adb"];
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
    }

    [RelayCommand]
    public void SelectPresetZoom(double targetZoom) => SetZoomInternal(targetZoom, sendToWorker: true);

    [RelayCommand]
    public void StepZoom(bool zoomIn) =>
        SetZoomInternal(zoomIn ? Zoom * 1.15 : Zoom / 1.15, sendToWorker: true);

    [RelayCommand(CanExecute = nameof(CanSpinThatShit))]
    public void SpinThatShit()
    {
        if (!IsStreaming || IsSpinning)
            return;
        _spinEffect.Trigger();
    }

    private bool CanSpinThatShit() => IsStreaming && !IsSpinning;

    [RelayCommand(CanExecute = nameof(CanToggleObamify))]
    public void ToggleObamify()
    {
        if (!IsStreaming)
            return;
        _obamifyEffect.Trigger();
    }

    private bool CanToggleObamify() => IsStreaming;

    [RelayCommand]
    public void TogglePortrait() => Portrait = !Portrait;

    [RelayCommand]
    public void SetLandscape(bool portrait) => Portrait = portrait;

    [RelayCommand]
    public void SetAspectRatio(string ar) => AspectRatio = ar;

    [RelayCommand]
    public void ToggleMirror() => Mirror = !Mirror;

    [RelayCommand]
    public void ToggleFlip180() => Flip180 = !Flip180;

    [RelayCommand]
    public void ToggleTorch() => Torch = !Torch;

    [RelayCommand]
    public void DismissError() => ErrorText = string.Empty;

    [RelayCommand]
    public void ToggleHelp() => IsHelpOpen = !IsHelpOpen;

    [RelayCommand]
    public void CloseHelp() => IsHelpOpen = false;

    [RelayCommand]
    public void Quit() => QuitRequested?.Invoke();

    partial void OnSelectedDeviceChanged(DeviceInfo? oldValue, DeviceInfo? newValue)
    {
        if (oldValue?.Serial == newValue?.Serial)
            return;

        Cameras.Clear();
        if (_autoProbe && newValue is { State: "device" })
            _ = RefreshCamerasAsync(newValue.Serial, CancellationToken.None);

        ScheduleRestartIfStreaming();
    }

    partial void OnSelectedCameraChanged(CameraInfo? oldValue, CameraInfo? newValue)
    {
        if (oldValue?.Id == newValue?.Id)
            return;

        bool initialDefaultProbe = oldValue is null && newValue is not null && newValue.Facing == SelectedCameraFacing;
        if (newValue is not null)
        {
            SelectedCameraFacing = newValue.Facing;
            ZoomMin = newValue.ZoomMin;
            ZoomMax = newValue.ZoomMax;
            SetZoomInternal(Zoom, sendToWorker: false);
        }

        if (!initialDefaultProbe)
            ScheduleRestartIfStreaming();
    }

    partial void OnTorchChanged(bool value)
    {
        if (IsStreaming)
            _session.SetTorch(value);
    }

    partial void OnMirrorChanged(bool value) => PushLiveTransform();
    partial void OnFlip180Changed(bool value) => PushLiveTransform();
    partial void OnPortraitChanged(bool value) => ScheduleRestartIfStreaming();
    partial void OnAspectRatioChanged(string value) => ScheduleRestartIfStreaming();

    partial void OnSelectedResolutionChanged(PresetOption? value)
    {
        if (_suppressConfigRestart || value is null || value.Key == _resolutionPreset)
            return;
        ResolutionPreset = value.Key;
    }

    partial void OnSelectedFpsChanged(IntOption? value)
    {
        if (_suppressConfigRestart || value is null || value.Value == _targetFps)
            return;
        TargetFps = value.Value;
    }

    partial void OnSelectedBitrateChanged(IntOption? value)
    {
        if (_suppressConfigRestart || value is null || value.Value == _bitrateMbps)
            return;
        BitrateMbps = value.Value;
    }

    partial void OnSelectedCodecChanged(PresetOption? value)
    {
        if (_suppressConfigRestart || value is null || value.Key == _videoCodec)
            return;
        VideoCodec = value.Key;
    }

    private async Task InitializeAsync()
    {
        _scrcpyVersion = await _discovery.GetScrcpyVersionAsync();
        await RefreshDevicesAsync();
    }

    private async Task RefreshCamerasAsync(string serial, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<CameraInfo> list = await _discovery.ListCamerasAsync(serial, ct);
            if (list.Count == 0)
                return;

            string? prevId = SelectedCamera?.Id;
            Cameras.Clear();
            foreach (CameraInfo raw in list)
            {
                string facingLabel = raw.Facing switch
                {
                    "back" => _loc["Back"],
                    "front" => _loc["Front"],
                    "external" => _loc["External"],
                    _ => raw.Facing,
                };
                Cameras.Add(raw with { Label = $"#{raw.Id} · {facingLabel} ({raw.MaxResolution})" });
            }

            CameraInfo? match = prevId is not null ? Cameras.FirstOrDefault(c => c.Id == prevId) : null;
            SelectedCamera = match ?? Cameras[0];
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Keep default camera when probing fails.
        }
    }

    private void RebuildLocalizedOptions()
    {
        _suppressConfigRestart = true;
        try
        {
            ResolutionOptions.Clear();
            ResolutionOptions.Add(new("max", _loc["Max"]));
            ResolutionOptions.Add(new("4k", "4K"));
            ResolutionOptions.Add(new("1440p", "1440p"));
            ResolutionOptions.Add(new("1080p", "1080p"));
            ResolutionOptions.Add(new("720p", "720p"));
            ResolutionOptions.Add(new("480p", "480p"));
            SelectedResolution = ResolutionOptions.FirstOrDefault(o => o.Key == _resolutionPreset) ?? ResolutionOptions[3];

            FpsOptions.Clear();
            FpsOptions.Add(new(0, _loc["Auto"]));
            FpsOptions.Add(new(30, _loc["30 fps"]));
            FpsOptions.Add(new(60, _loc["60 fps"]));
            FpsOptions.Add(new(120, _loc["120 fps"]));
            SelectedFps = FpsOptions.FirstOrDefault(o => o.Value == _targetFps) ?? FpsOptions[0];

            BitrateOptions.Clear();
            BitrateOptions.Add(new(0, _loc["Auto"]));
            BitrateOptions.Add(new(6, "6 Mbps"));
            BitrateOptions.Add(new(10, "10 Mbps"));
            BitrateOptions.Add(new(16, "16 Mbps"));
            BitrateOptions.Add(new(24, "24 Mbps"));
            BitrateOptions.Add(new(40, "40 Mbps"));
            SelectedBitrate = BitrateOptions.FirstOrDefault(o => o.Value == _bitrateMbps) ?? BitrateOptions[0];

            CodecOptions.Clear();
            CodecOptions.Add(new("h264", "H.264"));
            CodecOptions.Add(new("h265", "H.265"));
            CodecOptions.Add(new("av1", "AV1"));
            SelectedCodec = CodecOptions.FirstOrDefault(o => o.Key == _videoCodec) ?? CodecOptions[0];

            ShortcutItems.Clear();
            ShortcutItems.Add(new("Space", _loc["Start or stop webcam"]));
            ShortcutItems.Add(new("P", _loc["Toggle portrait or landscape"]));
            ShortcutItems.Add(new("M", _loc["Toggle horizontal mirror"]));
            ShortcutItems.Add(new("U", _loc["Toggle 180° flip"]));
            ShortcutItems.Add(new("T", _loc["Toggle camera torch"]));
            ShortcutItems.Add(new("+ / -", _loc["Zoom in or out"]));
            ShortcutItems.Add(new("R", _loc["Reset visual crop"]));
            ShortcutItems.Add(new("S", _loc["Spin the camera view in 3D"]));
            ShortcutItems.Add(new("O", _loc["Freeze frame and morph into Obama"]));
            ShortcutItems.Add(new("F5", _loc["Refresh ADB devices"]));
            ShortcutItems.Add(new("?", _loc["Show or hide the shortcuts"]));
            ShortcutItems.Add(new("Q", _loc["Quit"]));
        }
        finally
        {
            _suppressConfigRestart = false;
        }

        OnPropertyChanged(nameof(StreamButtonText));
        OnPropertyChanged(nameof(ObamifyButtonText));
        OnPropertyChanged(nameof(ObamifyTargetLabel));
        OnPropertyChanged(nameof(ViewfinderTitle));
        OnPropertyChanged(nameof(ViewfinderHint));
        OnPropertyChanged(nameof(StatusPillText));
    }

    private void SetZoomInternal(double targetZoom, bool sendToWorker)
    {
        double clamped = Math.Clamp(targetZoom, ZoomMin, ZoomMax);
        if (Math.Abs(clamped - Zoom) < 0.005)
            return;

        Zoom = clamped;
        if (sendToWorker && IsStreaming)
            _session.SetTargetZoom(clamped);
    }

    private void PushLiveTransform() =>
        _session.UpdateLiveTransform(new FrameTransform(_crop, Mirror, Flip180));

    private void ScheduleRestartIfStreaming([System.Runtime.CompilerServices.CallerMemberName] string? caller = null)
    {
        if (!IsStreamingOrStarting)
            return;

        DiagLog.Info("ViewModel", $"ScheduleRestartIfStreaming triggered by {caller}");

        CancelRestartDebounce();
        var cts = new CancellationTokenSource();
        _restartDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token);
                _dispatch(async () =>
                {
                    if (!cts.IsCancellationRequested && IsStreamingOrStarting)
                    {
                        _pendingRestart = true;
                        await StopStreamAsync();
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void OnSessionStarted(FrameDimensions dims) => _dispatch(() =>
    {
        IsStarting = false;
        IsStreaming = true;
        StreamWidth = dims.Width;
        StreamHeight = dims.Height;
    });

    private void OnSessionStopped() => _dispatch(async () =>
    {
        IsStarting = false;
        IsStreaming = false;
        StreamWidth = 0;
        StreamHeight = 0;
        LiveFps = 0.0;
        LiveBandwidthMbps = 0.0;
        IsSpinning = false;
        IsObamified = false;
        HasFrame = false;
        PreviewCleared?.Invoke();

        if (_pendingRestart)
        {
            _pendingRestart = false;
            await StartStreamAsync();
        }
    });

    private void OnSessionError(string message) => _dispatch(() =>
    {
        _pendingRestart = false;
        ErrorText = message;
    });

    private void CancelProbe()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
    }

    private void CancelRestartDebounce()
    {
        _restartDebounceCts?.Cancel();
        _restartDebounceCts?.Dispose();
        _restartDebounceCts = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancelProbe();
        CancelRestartDebounce();
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
