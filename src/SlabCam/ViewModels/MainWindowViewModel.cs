using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SlabCam.Discovery;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Platform;
using SlabCam.Sinks;
using SlabCam.Streaming;
using SlabCam.Vision;

namespace SlabCam.ViewModels;

public sealed record PresetOption(string Key, string Label);

public sealed record IntOption(int Value, string Label);

public sealed record DecoderOption(DecoderBackend Backend, string Label);

public sealed record ShortcutRow(string Keys, string Description);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IAdbDiscoveryService _discovery;
    private readonly IVirtualCameraSetup _virtualSetup;
    private readonly EffectPipeline _pipeline;
    private readonly ITriggerableVideoEffect _spinEffect;
    private readonly ObamifyEffect _obamifyEffect;
    private readonly VisionEffects _vision;
    private readonly StreamSession _session;
    private readonly Labels _labels;
    private readonly Action<Action> _dispatch;
    private readonly bool _autoProbe;

    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _restartDebounceCts;
    private string _scrcpyVersion = "5.0.1";

    // Guard flags prevent Avalonia ComboBox SelectionChanged/CollectionChanged Reset events
    // from clearing selections or triggering spurious stream restarts while updating lists.
    private bool _pendingRestart;
    private bool _suppressConfigRestart;
    private bool _suppressDeviceChange;
    private bool _suppressCameraChange;
    private int _disposed;
    private CropRect _crop = CropRect.FullFrame;

    public MainWindowViewModel(
        IAdbDiscoveryService discovery,
        IVirtualCameraSetup virtualSetup,
        EffectPipeline pipeline,
        ITriggerableVideoEffect spinEffect,
        ObamifyEffect obamifyEffect,
        Labels labels,
        IVideoSink? sink = null,
        VisionEffects? visionEffects = null,
        Action<Action>? dispatchToUi = null,
        bool autoProbe = true,
        SlabCamSettings? initialSettings = null
    )
    {
        _discovery = discovery;
        _virtualSetup = virtualSetup;
        _pipeline = pipeline;
        _spinEffect = spinEffect;
        _obamifyEffect = obamifyEffect;
        _obamifyEffect.Strength = ObamaStrength;
        _vision = visionEffects ?? VisionEffects.Create(new VisionTracker());
        _labels = labels;
        _dispatch = dispatchToUi ?? (static a => a());
        _autoProbe = autoProbe;

        _session = new StreamSession(_pipeline, sink);
        _session.StreamStarted += OnSessionStarted;
        _session.StreamStopped += OnSessionStopped;
        _session.StreamError += OnSessionError;
        _session.LiveFpsChanged += fps => _dispatch(() => LiveFps = fps);
        _session.LiveBandwidthMbpsChanged += mbps => _dispatch(() => LiveBandwidthMbps = mbps);
        _session.LiveLatencyMsChanged += ms => _dispatch(() => LiveLatencyMs = ms);
        _session.ZoomSynced += z =>
            _dispatch(() =>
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
        _vision.DealWithIt.ActiveChanged += active => _dispatch(() => IsDealingWithIt = active);
        _vision.Slap.Slapped += _spinEffect.Trigger;
        _vision.Tracker.Failed += error =>
            _dispatch(() => ErrorText = VisionFailedText(error, _labels));

        ApplyInitialSettings(initialSettings ?? new SlabCamSettings());
        VirtualDevice = _virtualSetup.FindVirtualDevice();
        RebuildOptions();

        if (_autoProbe)
            _ = InitializeAsync();
    }

    public Labels Labels => _labels;

    public event PreviewFrameHandler? PreviewFrame;
    public event Action? PreviewCleared;
    public event Action? QuitRequested;

    public ObservableCollection<DeviceInfo> Devices { get; } = [];
    public ObservableCollection<CameraInfo> Cameras { get; } = [];
    public ObservableCollection<PresetOption> ResolutionOptions { get; } = [];
    public ObservableCollection<IntOption> FpsOptions { get; } = [];
    public ObservableCollection<IntOption> BitrateOptions { get; } = [];
    public ObservableCollection<PresetOption> CodecOptions { get; } = [];
    public ObservableCollection<DecoderOption> DecoderOptions { get; } = [];
    public ObservableCollection<ShortcutRow> ShortcutItems { get; } = [];

    [ObservableProperty]
    public partial DeviceInfo? SelectedDevice { get; set; }

    [ObservableProperty]
    public partial CameraInfo? SelectedCamera { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsStreamingOrStarting),
        nameof(ShowSidebarStatus),
        nameof(StreamButtonText),
        nameof(ShowCropOverlay),
        nameof(StatusPillText)
    )]
    [NotifyCanExecuteChangedFor(
        nameof(SpinThatShitCommand),
        nameof(ToggleObamifyCommand),
        nameof(DealWithItCommand)
    )]
    public partial bool IsStreaming { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsStreamingOrStarting),
        nameof(ShowSidebarStatus),
        nameof(StreamButtonText),
        nameof(ViewfinderTitle),
        nameof(StatusPillText)
    )]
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
    [NotifyPropertyChangedFor(nameof(StatusPillText))]
    public partial double LiveLatencyMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ZoomSliderPosition),
        nameof(ZoomLabelText),
        nameof(StatusPillText),
        nameof(IsUwHighlighted),
        nameof(IsOneXHighlighted),
        nameof(IsTeleHighlighted)
    )]
    public partial double Zoom { get; set; } = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ZoomSliderPosition),
        nameof(HasUltrawide),
        nameof(IsUwHighlighted)
    )]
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

    public string ObamifyTargetLabel => $"Target: {CustomObamifyTargetName ?? _labels.Obama}";

    public string ObamaStrengthText =>
        $"{(ObamaStrength * 100.0).ToString("F0", CultureInfo.InvariantCulture)}%";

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
    [NotifyPropertyChangedFor(
        nameof(ShowCropOverlay),
        nameof(ViewfinderTitle),
        nameof(ViewfinderHint)
    )]
    public partial bool HasFrame { get; set; }

    [ObservableProperty]
    public partial bool IsHelpOpen { get; set; }

    [ObservableProperty]
    public partial bool ShowFunEffects { get; set; }

    /// <summary>Hides the preview pane and stops making preview frames, to save CPU.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSidebarStatus))]
    public partial bool HidePreview { get; set; }

    partial void OnHidePreviewChanged(bool value) => _session.PreviewEnabled = !value;

    /// <summary>With the preview hidden, the sidebar shows the stream status instead.</summary>
    public bool ShowSidebarStatus => HidePreview && IsStreamingOrStarting;

    /// <summary>Master switch for the face- and hand-tracking effects; off, the tracker never runs.</summary>
    [ObservableProperty]
    public partial bool ComputerVision { get; set; }

    partial void OnComputerVisionChanged(bool value)
    {
        if (value)
            return;
        (FaceFollow, BigHead, SlapToSpin, ShowTracking, ShowTuning) = (
            false,
            false,
            false,
            false,
            false
        );
        // Glasses that are on lift away rather than vanishing.
        if (_vision.DealWithIt.IsOn)
            _vision.DealWithIt.Trigger();
        _vision.Tracker.Unload();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DealWithItButtonText), nameof(ShowCropOverlay))]
    public partial bool IsDealingWithIt { get; set; }

    public string DealWithItButtonText =>
        IsDealingWithIt ? _labels.TakeGlassesOff : _labels.DealWithIt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCropOverlay))]
    public partial bool FaceFollow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCropOverlay))]
    public partial bool BigHead { get; set; }

    [ObservableProperty]
    public partial bool SlapToSpin { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCropOverlay))]
    public partial bool ShowTracking { get; set; }

    [ObservableProperty]
    public partial bool ShowTuning { get; set; }

    public IReadOnlyList<TuningGroup> TuningGroups => _vision.Tuning;

    partial void OnFaceFollowChanged(bool value) => _vision.FaceFollow.Enabled = value;

    partial void OnBigHeadChanged(bool value) => _vision.BigHead.Enabled = value;

    partial void OnSlapToSpinChanged(bool value) => _vision.Slap.Enabled = value;

    partial void OnShowTrackingChanged(bool value) => _vision.Tracking.Enabled = value;

    // The runtime's own error is wrapped in a type initializer failure that says nothing useful.
    // On Windows a missing runtime almost always means the Visual C++ runtime isn't installed.
    internal static string VisionFailedText(Exception error, Labels labels)
    {
        Exception cause = error.GetBaseException();
        return OperatingSystem.IsWindows() && cause is DllNotFoundException
            ? labels.VisionNeedsVcRuntime
            : string.Format(labels.VisionFailed, cause.Message);
    }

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

    [ObservableProperty]
    public partial DecoderOption? SelectedDecoder { get; set; }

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
            RebuildResolutionOptions();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PriorityHintText));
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
            OnPropertyChanged(nameof(PriorityHintText));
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
    private string _videoCodec = "h265";

    public DecoderBackend Decoder
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            if (DecoderOptions.FirstOrDefault(o => o.Backend == value) is { } match)
                SelectedDecoder = match;
            OnPropertyChanged();
            ScheduleRestartIfStreaming();
        }
    } = DecoderBackend.Auto;

    /// <summary>
    /// Derives the displayed stream-priority mode from which setting is left on Auto.
    /// </summary>
    public string PriorityHintText =>
        VideoPresets.ResolvePriority(TargetFps, BitrateMbps) switch
        {
            StreamPriority.FrameRate => _labels.PriorityFrameRate,
            StreamPriority.Quality => _labels.PriorityQuality,
            StreamPriority.Manual => _labels.PriorityManual,
            _ => _labels.PriorityBalanced,
        };

    public string AppVersion { get; } = GetAppVersion();

    private static string GetAppVersion()
    {
        string? informationalVersion = typeof(MainWindowViewModel)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informationalVersion)
            ? "vunknown"
            : $"v{informationalVersion.Split('+', 2)[0]}";
    }

    public double CropX => _crop.X;
    public double CropY => _crop.Y;
    public double CropW => _crop.W;
    public double CropH => _crop.H;
    public bool CropActive => !_crop.IsFullFrame;

    public bool IsStreamingOrStarting => IsStreaming || IsStarting;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasUltrawide => ZoomMin < 0.98;
    public bool HasTelephoto => SelectedCameraFacing == "back" && ZoomMax >= 4.9;

    // Effects that change the preview would leave the crop handles pointing at the wrong place.
    public bool ShowCropOverlay =>
        IsStreaming
        && HasFrame
        && !IsSpinning
        && !IsObamified
        && !IsDealingWithIt
        && !FaceFollow
        && !BigHead
        && !ShowTracking;
    public string ObamifyButtonText => IsObamified ? _labels.UnObamify : _labels.Obamify;

    public bool IsLandscape => !Portrait;
    public bool IsAspectNative => AspectRatio == "native";
    public bool IsAspect16x9 => AspectRatio == "16:9";
    public bool IsAspect1x1 => AspectRatio == "1:1";

    public bool IsUwHighlighted => Math.Abs(Zoom - ZoomMin) < 0.08;
    public bool IsOneXHighlighted => Math.Abs(Zoom - 1.0) < 0.12;
    public bool IsTeleHighlighted => Math.Abs(Zoom - 5.0) < 0.4;

    public string StreamButtonText =>
        IsStreaming ? _labels.Stop : (IsStarting ? _labels.Starting : _labels.Start);

    public string ViewfinderTitle =>
        IsStarting ? _labels.ConnectingToPhoneCamera : _labels.SlabCamViewfinder;

    public string ViewfinderHint =>
        Devices.Count == 0
            ? _labels.ConnectPhoneHint
            : $"Click and drag on the live feed to crop before streaming to {(string.IsNullOrEmpty(VirtualDevice) ? "SlabCam" : VirtualDevice)}.";

    public string StatusPillText =>
        IsStreaming
            ? $"LIVE · {StreamWidth}×{StreamHeight} · {LiveFps.ToString("F0", CultureInfo.InvariantCulture)} fps · {FormatBandwidth(LiveBandwidthMbps)} · {LiveLatencyMs.ToString("F0", CultureInfo.InvariantCulture)} ms latency · {Zoom.ToString("F1", CultureInfo.InvariantCulture)}x · {VirtualDevice}"
            : _labels.Starting;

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

    internal SlabCamSettings CaptureSettings() =>
        new SlabCamSettings(
            AspectRatio,
            ResolutionPreset,
            TargetFps,
            BitrateMbps,
            VideoCodec,
            Decoder,
            SelectedCameraFacing,
            Portrait,
            Mirror,
            Flip180,
            Torch,
            Zoom,
            _crop,
            CropLockAspect,
            ChangedTuning(),
            ComputerVision,
            HidePreview
        );

    // Only values the user changed are saved, so a later change to a default still reaches them.
    private Dictionary<string, double>? ChangedTuning()
    {
        Dictionary<string, double> changed = TuningGroups
            .SelectMany(g => g.Parameters)
            .Where(p => p.Value != p.Default)
            .ToDictionary(p => p.Key, p => p.Value);
        return changed.Count > 0 ? changed : null;
    }

    private void ApplyInitialSettings(SlabCamSettings settings)
    {
        _suppressConfigRestart = true;
        try
        {
            _resolutionPreset = settings.ResolutionPreset;
            _targetFps = settings.TargetFps;
            _bitrateMbps = settings.BitrateMbps;
            _videoCodec = settings.VideoCodec;
            Decoder = settings.Decoder;
            AspectRatio = settings.AspectRatio;
            SelectedCameraFacing = settings.CameraFacing;
            Portrait = settings.Portrait;
            Mirror = settings.Mirror;
            Flip180 = settings.Flip180;
            Torch = settings.Torch;
            Zoom = settings.Zoom;
            _crop = settings.Crop ?? CropRect.FullFrame;
            CropLockAspect = settings.CropLockAspect;
            ComputerVision = settings.ComputerVision;
            HidePreview = settings.HidePreview;
            foreach (TuningParameter p in TuningGroups.SelectMany(g => g.Parameters))
            {
                if (settings.EffectTuning?.TryGetValue(p.Key, out double value) == true)
                    p.Value = value;
            }
        }
        finally
        {
            _suppressConfigRestart = false;
        }

        PushLiveTransform();
    }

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
            ErrorText = _labels.ConnectPhoneError;
            return;
        }

        if (string.IsNullOrEmpty(ToolPaths.FindBundledTool("ffmpeg")))
        {
            ErrorText = _labels.MissingFfmpeg;
            return;
        }

        IsStarting = true;
        VirtualDeviceResult setupResult = await _virtualSetup.EnsureVirtualDeviceAsync();
        if (!IsStarting)
            return;

        switch (setupResult)
        {
            case VirtualDeviceReady(var devPath):
                VirtualDevice = devPath;
                break;
            case VirtualDeviceError(var message):
                IsStarting = false;
                ErrorText = message;
                return;
        }

        PushLiveTransform();

        int mbps = VideoPresets.ResolveBitrateMbps(
            ResolutionPreset,
            TargetFps,
            BitrateMbps,
            SelectedDevice?.IsWireless ?? false
        );
        string orient = VideoPresets.BuildCaptureOrientation(
            Portrait,
            SelectedCameraFacing,
            Mirror,
            Flip180
        );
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
            VideoCodec: VideoCodec,
            VideoCodecOptions: VideoPresets.BuildVideoCodecOptions(TargetFps),
            Decoder: Decoder
        );

        _session.Start(config);
    }

    public async Task StopStreamAsync(bool keepOutputOpen = false)
    {
        CancelRestartDebounce();
        await _session.StopAsync(keepOutputOpen);

        // Not running: release a device a settings restart held open but never resumed.
        if (!keepOutputOpen && !_session.IsRunning)
            _session.ReleaseOutput();

        if (!_session.IsRunning && (IsStarting || IsStreaming))
        {
            IsStarting = false;
            IsStreaming = false;
        }
    }

    public AdbPairingViewModel CreatePairing() => new(_discovery, _labels);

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
            string? prevSerial = SelectedDevice?.Serial;

            IReadOnlyList<DeviceInfo> list = await _discovery.ListDevicesAsync(ct);

            DeviceInfo? matchedCurrent = null;
            DeviceInfo? firstReady = null;

            _suppressDeviceChange = true;
            try
            {
                SelectedDevice = null;
                Devices.Clear();
                foreach (DeviceInfo raw in list)
                {
                    string transport = raw.IsWireless ? _labels.WiFi : _labels.Usb;
                    string label =
                        raw.State == "device"
                            ? $"{raw.Model} ({transport})"
                            : $"{raw.Model} ({transport} - {raw.State})";
                    DeviceInfo item = raw with { Label = label };
                    Devices.Add(item);

                    if (item.State == "device")
                    {
                        firstReady ??= item;
                        if (prevSerial is not null && item.Serial == prevSerial)
                            matchedCurrent = item;
                    }
                }

                SelectedDevice = matchedCurrent ?? firstReady;
            }
            finally
            {
                _suppressDeviceChange = false;
            }

            OnPropertyChanged(nameof(ViewfinderHint));

            string? newSerial = SelectedDevice?.Serial;
            bool deviceActuallyChanged = !string.Equals(
                prevSerial,
                newSerial,
                StringComparison.Ordinal
            );

            if (deviceActuallyChanged)
            {
                _suppressCameraChange = true;
                try
                {
                    SelectedCamera = null;
                    Cameras.Clear();
                }
                finally
                {
                    _suppressCameraChange = false;
                }

                if (SelectedDevice is { State: "device" })
                    await RefreshCamerasAsync(SelectedDevice.Serial, ct);
                else
                    RebuildCameraDependentOptions();

                ScheduleRestartIfStreaming();
            }
            else if (SelectedDevice is { State: "device" } && Cameras.Count == 0)
            {
                await RefreshCamerasAsync(SelectedDevice.Serial, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (FileNotFoundException)
        {
            ErrorText = _labels.MissingAdb;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
    }

    [RelayCommand]
    public void SelectPresetZoom(double targetZoom) =>
        SetZoomInternal(targetZoom, sendToWorker: true);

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

    [RelayCommand(CanExecute = nameof(CanDealWithIt))]
    public void DealWithIt() => _vision.DealWithIt.Trigger();

    private bool CanDealWithIt() => IsStreaming;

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
        if (_suppressDeviceChange || oldValue?.Serial == newValue?.Serial)
            return;

        _suppressCameraChange = true;
        try
        {
            SelectedCamera = null;
            Cameras.Clear();
        }
        finally
        {
            _suppressCameraChange = false;
        }

        if (_autoProbe && newValue is { State: "device" })
        {
            CancelProbe();
            _probeCts = new CancellationTokenSource();
            _ = RefreshCamerasAsync(newValue.Serial, _probeCts.Token);
        }
        else
        {
            RebuildCameraDependentOptions();
        }

        ScheduleRestartIfStreaming();
    }

    partial void OnSelectedCameraChanged(CameraInfo? oldValue, CameraInfo? newValue)
    {
        if (_suppressCameraChange || oldValue?.Id == newValue?.Id)
            return;

        bool initialDefaultProbe =
            oldValue is null && newValue is not null && newValue.Facing == SelectedCameraFacing;
        ApplySelectedCamera(newValue, triggerRestart: !initialDefaultProbe);
    }

    partial void OnTorchChanged(bool value)
    {
        if (IsStreaming)
            _session.SetTorch(value);
    }

    partial void OnMirrorChanged(bool value) => ScheduleRestartIfStreaming();

    partial void OnFlip180Changed(bool value) => ScheduleRestartIfStreaming();

    partial void OnPortraitChanged(bool value) => ScheduleRestartIfStreaming();

    partial void OnAspectRatioChanged(string value)
    {
        RebuildResolutionOptions();
        ScheduleRestartIfStreaming();
    }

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

    partial void OnSelectedDecoderChanged(DecoderOption? value)
    {
        if (_suppressConfigRestart || value is null)
            return;
        Decoder = value.Backend;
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
            CameraInfo chosen;

            _suppressCameraChange = true;
            try
            {
                SelectedCamera = null;
                Cameras.Clear();
                foreach (CameraInfo raw in list)
                {
                    string facingLabel = raw.Facing switch
                    {
                        "back" => _labels.Back,
                        "front" => _labels.Front,
                        "external" => _labels.External,
                        _ => raw.Facing,
                    };
                    Cameras.Add(
                        raw with
                        {
                            Label = $"#{raw.Id} · {facingLabel} ({raw.MaxResolution})",
                        }
                    );
                }

                CameraInfo? match = prevId is not null
                    ? Cameras.FirstOrDefault(c => c.Id == prevId)
                    : null;
                CameraInfo? preferredFacing = Cameras.FirstOrDefault(c =>
                    c.Facing == SelectedCameraFacing
                );
                chosen = match ?? preferredFacing ?? Cameras[0];
                SelectedCamera = chosen;
            }
            finally
            {
                _suppressCameraChange = false;
            }

            bool initialDefaultProbe = prevId is null && chosen.Facing == SelectedCameraFacing;
            bool triggerRestart =
                !initialDefaultProbe && !string.Equals(prevId, chosen.Id, StringComparison.Ordinal);
            ApplySelectedCamera(chosen, triggerRestart);
        }
        catch (OperationCanceledException) { }
        catch
        {
            // Keep default camera when probing fails.
        }
    }

    private void ApplySelectedCamera(CameraInfo? camera, bool triggerRestart)
    {
        if (camera is not null)
        {
            SelectedCameraFacing = camera.Facing;
            ZoomMin = camera.ZoomMin;
            ZoomMax = camera.ZoomMax;
            SetZoomInternal(Zoom, sendToWorker: false);
        }

        RebuildCameraDependentOptions();

        if (triggerRestart)
            ScheduleRestartIfStreaming();
    }

    private void RebuildCameraDependentOptions()
    {
        _suppressConfigRestart = true;
        try
        {
            RebuildFpsOptionsLocked();
            RebuildResolutionOptionsLocked();
        }
        finally
        {
            _suppressConfigRestart = false;
        }
    }

    private void RebuildResolutionOptions()
    {
        _suppressConfigRestart = true;
        try
        {
            RebuildResolutionOptionsLocked();
        }
        finally
        {
            _suppressConfigRestart = false;
        }
    }

    private void RebuildFpsOptionsLocked()
    {
        SelectedFps = null;
        FpsOptions.Clear();
        FpsOptions.Add(new(0, _labels.Auto));
        foreach (int fps in VideoPresets.GetSupportedFpsOptions(SelectedCamera))
            FpsOptions.Add(new(fps, $"{fps} fps"));

        if (
            SelectedCamera is not null
            && _targetFps != 0
            && FpsOptions.All(o => o.Value != _targetFps)
        )
        {
            int fallback = FpsOptions
                .Where(o => o.Value > 0 && o.Value <= _targetFps)
                .Select(o => o.Value)
                .DefaultIfEmpty(0)
                .Max();
            _targetFps = fallback;
            OnPropertyChanged(nameof(TargetFps));
            OnPropertyChanged(nameof(PriorityHintText));
        }

        SelectedFps = FpsOptions.FirstOrDefault(o => o.Value == _targetFps) ?? FpsOptions[0];
    }

    private void RebuildResolutionOptionsLocked()
    {
        SelectedResolution = null;
        ResolutionOptions.Clear();

        IReadOnlyList<FrameDimensions> hwSizes = VideoPresets.FilterSizesForAspectAndFps(
            SelectedCamera,
            AspectRatio,
            _targetFps
        );
        // Before the camera is discovered, keep a saved exact size instead of resetting it.
        FrameDimensions savedSize = default;
        bool keepSavedSize =
            SelectedCamera is null
            && VideoPresets.TryParseExactSize(_resolutionPreset, out savedSize);
        if (keepSavedSize)
            hwSizes = [savedSize];

        if (hwSizes.Count > 0)
        {
            foreach (FrameDimensions d in hwSizes)
                ResolutionOptions.Add(
                    new(VideoPresets.FormatExactSizeKey(d), VideoPresets.FormatExactSizeLabel(d))
                );
        }
        else
        {
            ResolutionOptions.Add(new("max", _labels.Max));
            ResolutionOptions.Add(new("4k", "4K"));
            ResolutionOptions.Add(new("1440p", "1440p"));
            ResolutionOptions.Add(new("1080p", "1080p"));
            ResolutionOptions.Add(new("720p", "720p"));
            ResolutionOptions.Add(new("480p", "480p"));
        }

        string bestKey = keepSavedSize
            ? _resolutionPreset
            : VideoPresets.SelectBestResolutionKey(
                ResolutionOptions.Select(o => o.Key).ToList(),
                _resolutionPreset
            );
        if (!string.Equals(_resolutionPreset, bestKey, StringComparison.Ordinal))
        {
            _resolutionPreset = bestKey;
            OnPropertyChanged(nameof(ResolutionPreset));
        }

        SelectedResolution = ResolutionOptions.FirstOrDefault(o => o.Key == _resolutionPreset)
            ?? ResolutionOptions[0];
    }

    private void RebuildOptions()
    {
        _suppressConfigRestart = true;
        try
        {
            RebuildFpsOptionsLocked();
            RebuildResolutionOptionsLocked();

            SelectedBitrate = null;
            BitrateOptions.Clear();
            BitrateOptions.Add(new(0, _labels.Auto));
            BitrateOptions.Add(new(6, "6 Mbps"));
            BitrateOptions.Add(new(10, "10 Mbps"));
            BitrateOptions.Add(new(16, "16 Mbps"));
            BitrateOptions.Add(new(24, "24 Mbps"));
            BitrateOptions.Add(new(40, "40 Mbps"));
            SelectedBitrate = BitrateOptions.FirstOrDefault(o => o.Value == _bitrateMbps)
                ?? BitrateOptions[0];

            SelectedCodec = null;
            CodecOptions.Clear();
            CodecOptions.Add(new("h264", "H.264"));
            CodecOptions.Add(new("h265", "H.265"));
            CodecOptions.Add(new("av1", "AV1"));
            SelectedCodec = CodecOptions.FirstOrDefault(o => o.Key == _videoCodec)
                ?? CodecOptions[0];

            SelectedDecoder = null;
            DecoderOptions.Clear();
            DecoderOptions.Add(new(DecoderBackend.Auto, _labels.Auto));
            DecoderOptions.Add(new(DecoderBackend.Cuda, _labels.DecoderCuda));
            if (OperatingSystem.IsLinux())
                DecoderOptions.Add(new(DecoderBackend.Vaapi, _labels.DecoderVaapi));
            else if (OperatingSystem.IsWindows())
                DecoderOptions.Add(new(DecoderBackend.D3D11va, _labels.DecoderD3D11va));
            DecoderOptions.Add(new(DecoderBackend.Cpu, _labels.DecoderCpu));
            SelectedDecoder = DecoderOptions.FirstOrDefault(o => o.Backend == Decoder)
                ?? DecoderOptions[0];

            ShortcutItems.Clear();
            ShortcutItems.Add(new("Space", _labels.StartOrStopWebcam));
            ShortcutItems.Add(new("P", _labels.TogglePortraitOrLandscape));
            ShortcutItems.Add(new("M", _labels.ToggleHorizontalMirror));
            ShortcutItems.Add(new("U", _labels.Toggle180Flip));
            ShortcutItems.Add(new("T", _labels.ToggleCameraTorch));
            ShortcutItems.Add(new("+ / -", _labels.ZoomInOrOut));
            ShortcutItems.Add(new("R", _labels.ResetVisualCrop));
            ShortcutItems.Add(new("S", _labels.SpinTheCameraViewIn3D));
            ShortcutItems.Add(new("O", _labels.FreezeFrameAndMorphIntoObama));
            ShortcutItems.Add(new("F5", _labels.RefreshAdbDevices));
            ShortcutItems.Add(new("?", _labels.ShowOrHideTheShortcuts));
            ShortcutItems.Add(new("Q", _labels.Quit));
        }
        finally
        {
            _suppressConfigRestart = false;
        }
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

    private void PushLiveTransform() => _session.UpdateLiveTransform(new FrameTransform(_crop));

    private void ScheduleRestartIfStreaming([CallerMemberName] string? caller = null)
    {
        if (!IsStreamingOrStarting)
            return;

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
                    try
                    {
                        if (!cts.IsCancellationRequested && IsStreamingOrStarting)
                        {
                            _pendingRestart = true;
                            await StopStreamAsync(keepOutputOpen: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        ErrorText = ex.Message;
                    }
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void OnSessionStarted(FrameDimensions dims) =>
        _dispatch(() =>
        {
            IsStarting = false;
            IsStreaming = true;
            StreamWidth = dims.Width;
            StreamHeight = dims.Height;
        });

    private void OnSessionStopped() =>
        _dispatch(async () =>
        {
            try
            {
                IsStarting = false;
                IsStreaming = false;
                StreamWidth = 0;
                StreamHeight = 0;
                LiveFps = 0.0;
                LiveBandwidthMbps = 0.0;
                LiveLatencyMs = 0.0;
                IsSpinning = false;
                IsObamified = false;
                IsDealingWithIt = false;
                HasFrame = false;
                PreviewCleared?.Invoke();

                if (_pendingRestart)
                {
                    _pendingRestart = false;
                    await _session.StopAsync(keepOutputOpen: true);
                    await StartStreamAsync();
                }
            }
            catch (Exception ex)
            {
                ErrorText = ex.Message;
            }
        });

    private void OnSessionError(string message) =>
        _dispatch(() =>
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
