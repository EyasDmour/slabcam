using System.Buffers.Binary;
using System.Text;
using SlabCam.Discovery;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Services;
using SlabCam.Sinks;
using SlabCam.Streaming;
using SlabCam.ViewModels;
using SlabCam.Views;
using Xunit;

namespace SlabCam.Tests;

public sealed class ViewModelTests
{
    private sealed class FakeDiscoveryService : IAdbDiscoveryService
    {
        public IReadOnlyList<DeviceInfo> DevicesToReturn { get; set; } = [];
        public IReadOnlyList<CameraInfo> CamerasToReturn { get; set; } = [];
        public int ListCamerasCalls { get; private set; }

        public Task<string> GetScrcpyVersionAsync(CancellationToken ct = default) =>
            Task.FromResult("5.0.1");

        public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) =>
            Task.FromResult(DevicesToReturn);

        public Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(
            string serial,
            CancellationToken ct = default
        )
        {
            ListCamerasCalls++;
            return Task.FromResult(CamerasToReturn);
        }

        public Func<IReadOnlyList<MdnsService>> MdnsServices { get; set; } = () => [];
        public (bool Paired, string Message) PairResult { get; set; } = (true, "");
        public IReadOnlyList<DeviceInfo> DevicesAfterPairing { get; set; } = [];
        public List<(string Address, string Secret)> PairCalls { get; } = [];
        public Action? OnPair { get; set; }

        public Task<IReadOnlyList<MdnsService>> ListMdnsServicesAsync(
            CancellationToken ct = default
        ) => Task.FromResult(MdnsServices());

        public Task<(bool Paired, string Message)> PairAsync(
            string address,
            string secret,
            CancellationToken ct = default
        )
        {
            PairCalls.Add((address, secret));
            OnPair?.Invoke();
            if (PairResult.Paired)
                DevicesToReturn = DevicesAfterPairing;
            return Task.FromResult(PairResult);
        }
    }

    private static readonly DeviceInfo WirelessPhone = new(
        "adb-R5CX-AbCdEf._adb-tls-connect._tcp",
        "device",
        "Phone",
        true,
        "Phone (Wi-Fi)"
    );

    private sealed class FakeVirtualCameraSetup : IVirtualCameraSetup
    {
        public string FindVirtualDevice() => "/dev/video2";

        public Task<VirtualDeviceResult> EnsureVirtualDeviceAsync(CancellationToken ct = default) =>
            Task.FromResult<VirtualDeviceResult>(new VirtualDeviceReady("/dev/video2"));
    }

    private sealed class NullSink : IVideoSink
    {
        public bool IsOpen { get; private set; }
        public string DevicePath { get; private set; } = string.Empty;

        public SinkOpenResult Open(string devicePath, int width, int height, double fps)
        {
            IsOpen = true;
            DevicePath = devicePath;
            return new SinkOpened();
        }

        public bool WriteFrame(ReadOnlySpan<byte> yuv420) => true;

        public void Close() => IsOpen = false;

        public void Dispose() => Close();
    }

    [Fact]
    public void ViewModelPresetsZoomStabilityCropAndSpinGuard()
    {
        Assert.Equal(4, VideoPresets.AutoBitrateMbps("480p"));
        Assert.Equal(16, VideoPresets.AutoBitrateMbps("1080p"));
        Assert.Equal(40, VideoPresets.AutoBitrateMbps("max"));
        Assert.Equal(1920, VideoPresets.PresetMaxSize("1080p", "16:9"));
        Assert.Equal(1080, VideoPresets.PresetMaxSize("1080p", "1:1"));
        Assert.Equal(1440, VideoPresets.PresetMaxSize("1080p", "native"));
        Assert.Equal(0, VideoPresets.PresetMaxSize("max", "16:9"));

        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        vm.SetZoom(100.0);
        Assert.Equal(vm.ZoomMax, vm.Zoom, 3);
        vm.SetZoom(0.01);
        Assert.Equal(vm.ZoomMin, vm.Zoom, 3);

        vm.SetCrop(0.25, 0.25, 0.5, 0.5);
        Assert.True(vm.CropActive);
        vm.ResetCrop();
        Assert.False(vm.CropActive);

        vm.SetZoom(0.6);
        vm.BitrateMbps = 24;
        Assert.Equal(24, vm.BitrateMbps);
        Assert.Equal(0.6, vm.Zoom, 3);
        Assert.False(vm.CropActive);

        // Spin & Obamify commands stay disabled when not streaming, and CropOverlay obeys HasFrame & !IsSpinning & !IsObamified.
        Assert.False(vm.SpinThatShitCommand.CanExecute(null));
        Assert.False(vm.ToggleObamifyCommand.CanExecute(null));
        Assert.False(vm.ShowCropOverlay);
        vm.IsStreaming = true;
        Assert.False(vm.ShowCropOverlay);
        vm.HasFrame = true;
        Assert.True(vm.ShowCropOverlay);
        Assert.True(vm.SpinThatShitCommand.CanExecute(null));
        Assert.True(vm.ToggleObamifyCommand.CanExecute(null));

        // Trigger Obamify, check state, and verify Spin stays allowed on top of Obamify, then toggle off.
        Assert.Equal("Obamify", vm.ObamifyButtonText);
        vm.ToggleObamifyCommand.Execute(null);
        Assert.True(vm.IsObamified);
        Assert.Equal("Un-Obamify", vm.ObamifyButtonText);
        Assert.False(vm.ShowCropOverlay);
        Assert.True(vm.SpinThatShitCommand.CanExecute(null));
        vm.ToggleObamifyCommand.Execute(null);
        Assert.False(vm.IsObamified);
        Assert.Equal("Obamify", vm.ObamifyButtonText);
        Assert.True(vm.ShowCropOverlay);

        vm.SpinThatShitCommand.Execute(null);
        Assert.True(vm.IsSpinning);
        Assert.False(vm.ShowCropOverlay);
        Assert.False(vm.SpinThatShitCommand.CanExecute(null));
    }

    [Fact]
    public void PriorityHintTracksFrameRateAndBitrateSettings()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        Assert.Equal("Priority: balanced", vm.PriorityHintText);
        vm.TargetFps = 60;
        Assert.Equal("Priority: frame rate", vm.PriorityHintText);
        vm.BitrateMbps = 24;
        Assert.Equal("Priority: manual", vm.PriorityHintText);
        vm.TargetFps = 0;
        Assert.Equal("Priority: quality", vm.PriorityHintText);
    }

    [Fact]
    public async Task InitialCameraProbeUpdatesZoomRangeWithoutRestartingStream()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        vm.IsStreaming = true;
        var probedDefault = new CameraInfo(
            "0",
            "back",
            "4000x3000",
            0.5,
            25.0,
            "#0 · Back (4000x3000)"
        );
        vm.Cameras.Add(probedDefault);
        vm.SelectedCamera = probedDefault;

        // Wait past the 250ms restart debounce window.
        await Task.Delay(350);
        Assert.Equal(0.5, vm.ZoomMin, 3);
        Assert.Equal(25.0, vm.ZoomMax, 3);
        Assert.True(vm.IsStreaming);
    }

    [Fact]
    public void LabelsAreAllNonEmpty()
    {
        var labels = new Labels();
        foreach (var property in typeof(Labels).GetProperties())
        {
            string? value = property.GetValue(labels) as string;
            Assert.False(string.IsNullOrWhiteSpace(value), $"Empty Labels.{property.Name}");
        }
    }

    [Fact]
    public void DisposeIsIdempotentForViewModel()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        vm.Dispose();
        vm.Dispose();
    }

    [Fact]
    public void TargetCropGeometryClampsAndCentersSquare()
    {
        Avalonia.Rect init = TargetImageProcessor.ComputeInitialSquareCrop(1920, 1080);
        Assert.Equal(new Avalonia.Rect(420, 0, 1080, 1080), init);

        Avalonia.Rect portrait = TargetImageProcessor.ComputeInitialSquareCrop(600, 1000);
        Assert.Equal(new Avalonia.Rect(0, 200, 600, 600), portrait);

        Avalonia.Rect clamped = TargetImageProcessor.ClampSquareCrop(
            new Avalonia.Rect(-50, 900, 300, 300),
            1000,
            1000
        );
        Assert.Equal(new Avalonia.Rect(0, 700, 300, 300), clamped);

        Avalonia.Rect tooBig = TargetImageProcessor.ClampSquareCrop(
            new Avalonia.Rect(100, 100, 2000, 2000),
            500,
            400
        );
        Assert.Equal(new Avalonia.Rect(100, 0, 400, 400), tooBig);
    }

    [Fact]
    public void SetAndResetCustomObamifyTargetUpdatesState()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        Assert.False(vm.HasCustomObamifyTarget);
        Assert.Equal("Target: Obama", vm.ObamifyTargetLabel);

        ObamifyTarget custom = ObamifyAssets.CreateCustomTarget(32, new byte[32 * 32 * 3]);
        vm.SetCustomObamifyTarget(custom, "cat.png");

        Assert.True(vm.HasCustomObamifyTarget);
        Assert.Equal("Target: cat.png", vm.ObamifyTargetLabel);
        Assert.Same(custom, obamify.CustomTarget);

        vm.ResetObamifyTargetCommand.Execute(null);
        Assert.False(vm.HasCustomObamifyTarget);
        Assert.Equal("Target: Obama", vm.ObamifyTargetLabel);
        Assert.Null(obamify.CustomTarget);
    }

    [Fact]
    public void StatusPillIncludesFormattedBandwidth()
    {
        Assert.Equal("0.0 Mbps", MainWindowViewModel.FormatBandwidth(0.0));
        Assert.Equal("0.0 Mbps", MainWindowViewModel.FormatBandwidth(double.NaN));
        Assert.Equal("650 kbps", MainWindowViewModel.FormatBandwidth(0.65));
        Assert.Equal("15.8 Mbps", MainWindowViewModel.FormatBandwidth(15.84));

        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        vm.IsStreaming = true;
        vm.StreamWidth = 1920;
        vm.StreamHeight = 1080;
        vm.LiveFps = 30;
        vm.LiveBandwidthMbps = 15.84;
        vm.LiveLatencyMs = 103.6;

        Assert.Equal(
            "LIVE · 1920×1080 · 30 fps · 15.8 Mbps · 104 ms latency · 1.0x · /dev/video2",
            vm.StatusPillText
        );
    }

    [Fact]
    public void CodecOptionsFunEffectsToggleAndIvfFraming()
    {
        Assert.Equal("h264", VideoPresets.NormalizeVideoCodec(null));
        Assert.Equal("h265", VideoPresets.NormalizeVideoCodec("HEVC"));
        Assert.Equal("av1", VideoPresets.NormalizeVideoCodec("av1"));
        Assert.Equal(0x68323634u, VideoPresets.ScrcpyCodecId("h264"));
        Assert.Equal(0x68323635u, VideoPresets.ScrcpyCodecId("h265"));
        Assert.Equal(0x00617631u, VideoPresets.ScrcpyCodecId("av1"));
        byte[] fileHdr = IvfFramer.CreateFileHeader("AV01", 1920, 1080, 60);
        Assert.Equal(32, fileHdr.Length);
        Assert.Equal("DKIF", Encoding.ASCII.GetString(fileHdr, 0, 4));
        Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(fileHdr.AsSpan(4, 2)));
        Assert.Equal((ushort)32, BinaryPrimitives.ReadUInt16LittleEndian(fileHdr.AsSpan(6, 2)));
        Assert.Equal("AV01", Encoding.ASCII.GetString(fileHdr, 8, 4));
        Assert.Equal((ushort)1920, BinaryPrimitives.ReadUInt16LittleEndian(fileHdr.AsSpan(12, 2)));
        Assert.Equal((ushort)1080, BinaryPrimitives.ReadUInt16LittleEndian(fileHdr.AsSpan(14, 2)));
        Assert.Equal(60u, BinaryPrimitives.ReadUInt32LittleEndian(fileHdr.AsSpan(16, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(fileHdr.AsSpan(20, 4)));

        byte[] frameHdr = new byte[12];
        IvfFramer.WriteFrameHeader(frameHdr, 4321, 7ul);
        Assert.Equal(4321u, BinaryPrimitives.ReadUInt32LittleEndian(frameHdr.AsSpan(0, 4)));
        Assert.Equal(7ul, BinaryPrimitives.ReadUInt64LittleEndian(frameHdr.AsSpan(4, 8)));

        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: false
        );

        Assert.False(vm.ShowFunEffects);
        vm.ShowFunEffects = true;
        Assert.True(vm.ShowFunEffects);

        Assert.Equal("h265", vm.VideoCodec);
        Assert.Equal(["h264", "h265", "av1"], vm.CodecOptions.Select(o => o.Key).ToArray());
        Assert.Equal(DecoderBackend.Auto, vm.Decoder);

        vm.VideoCodec = "h264";
        Assert.Equal("h264", vm.SelectedCodec?.Key);
        vm.SelectedCodec = vm.CodecOptions[2];
        Assert.Equal("av1", vm.VideoCodec);
    }

    [Fact]
    public async Task DynamicHardwareResolutionsAndSafeRefreshDevices()
    {
        var backCam = new CameraInfo(
            "0",
            "back",
            "4000x3000",
            0.6,
            30.0,
            "#0 · Back (4000x3000)",
            SupportedSizes:
            [
                new FrameDimensions(4000, 3000),
                new FrameDimensions(3840, 2160),
                new FrameDimensions(2688, 1512),
                new FrameDimensions(1920, 1920),
                new FrameDimensions(1920, 1440),
                new FrameDimensions(1920, 1080),
                new FrameDimensions(1080, 1080),
                new FrameDimensions(1280, 720),
            ],
            HighSpeedModes:
            [
                new HighSpeedCameraMode(new FrameDimensions(1920, 1080), [120, 240]),
                new HighSpeedCameraMode(new FrameDimensions(1280, 720), [120, 240]),
            ],
            SupportedFps: [15, 24, 30, 60]
        );

        var frontCam = new CameraInfo(
            "1",
            "front",
            "3440x2448",
            0.9,
            10.0,
            "#1 · Front (3440x2448)",
            SupportedSizes:
            [
                new FrameDimensions(3440, 2448),
                new FrameDimensions(3264, 2448),
                new FrameDimensions(1920, 1920),
                new FrameDimensions(1920, 1440),
                new FrameDimensions(1920, 1080),
                new FrameDimensions(1080, 1080),
                new FrameDimensions(1280, 720),
            ],
            HighSpeedModes: null,
            SupportedFps: [15, 24, 30, 60]
        );

        var usbPhone = new DeviceInfo("USB123", "device", "Pixel 11", false, "Pixel 11 (USB)");
        var wifiPhone = new DeviceInfo(
            "WIFI456:5555",
            "device",
            "Pixel 11",
            true,
            "Pixel 11 (Wi-Fi)"
        );

        var fakeDiscovery = new FakeDiscoveryService
        {
            DevicesToReturn = [usbPhone],
            CamerasToReturn = [backCam, frontCam],
        };

        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var loc = new Labels();
        using var vm = new MainWindowViewModel(
            fakeDiscovery,
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            loc,
            new NullSink(),
            autoProbe: true
        );

        // Simulate Avalonia ComboBox clearing SelectedItem when ItemsSource emits Reset on Clear().
        vm.Devices.CollectionChanged += (_, _) =>
        {
            if (vm.Devices.Count == 0)
                vm.SelectedDevice = null;
        };

        await vm.RefreshDevicesAsync();

        Assert.Equal("USB123", vm.SelectedDevice?.Serial);
        Assert.Equal("0", vm.SelectedCamera?.Id);
        Assert.Equal("1920x1080", vm.ResolutionPreset);
        Assert.Equal(
            ["3840x2160", "2688x1512", "1920x1080", "1280x720"],
            vm.ResolutionOptions.Select(o => o.Key).ToArray()
        );
        Assert.Equal([0, 15, 24, 30, 60, 120, 240], vm.FpsOptions.Select(o => o.Value).ToArray());

        // Switching AspectRatio to 1:1 exposes only real 1:1 sizes.
        vm.SetAspectRatio("1:1");
        Assert.Equal(["1920x1920", "1080x1080"], vm.ResolutionOptions.Select(o => o.Key).ToArray());
        Assert.Equal("1080x1080", vm.ResolutionPreset);

        // Switching to native excludes 1:1 square sizes.
        vm.SetAspectRatio("native");
        Assert.Equal(["4000x3000", "1920x1440"], vm.ResolutionOptions.Select(o => o.Key).ToArray());

        // Select 120 fps on back camera -> high-speed sizes offered, then switch to front -> clamps FPS to 60.
        vm.TargetFps = 120;
        Assert.Equal(["1920x1080", "1280x720"], vm.ResolutionOptions.Select(o => o.Key).ToArray());

        vm.SelectedCamera = vm.Cameras[1];
        Assert.Equal("1", vm.SelectedCamera?.Id);
        Assert.Equal(60, vm.TargetFps);
        Assert.Equal([0, 15, 24, 30, 60], vm.FpsOptions.Select(o => o.Value).ToArray());

        // Refreshing devices while streaming on Front camera #1 preserves device, Front camera, and stream state.
        vm.IsStreaming = true;
        int cameraCallsBeforeRefresh = fakeDiscovery.ListCamerasCalls;
        fakeDiscovery.DevicesToReturn = [usbPhone, wifiPhone];

        await vm.RefreshDevicesAsync();
        await Task.Delay(320);

        Assert.True(vm.IsStreaming);
        Assert.Equal(2, vm.Devices.Count);
        Assert.Equal("USB123", vm.SelectedDevice?.Serial);
        Assert.Equal("1", vm.SelectedCamera?.Id);
        Assert.Equal(cameraCallsBeforeRefresh, fakeDiscovery.ListCamerasCalls);
    }

    [Fact]
    public async Task InitialSettingsRestoreAndCaptureAcrossCameraDiscovery()
    {
        CameraInfo backCamera = new(
            "0",
            "back",
            "4000x3000",
            0.6,
            30.0,
            "Back",
            SupportedSizes: [new FrameDimensions(1920, 1080)],
            SupportedFps: [30, 60]
        );
        CameraInfo frontCamera = new(
            "1",
            "front",
            "1920x1920",
            1.0,
            10.0,
            "Front",
            SupportedSizes: [new FrameDimensions(1920, 1920)],
            SupportedFps: [30, 60, 240]
        );
        var phone = new DeviceInfo("USB123", "device", "Pixel", false, "Pixel (USB)");
        var discovery = new FakeDiscoveryService
        {
            DevicesToReturn = [phone],
            CamerasToReturn = [backCamera, frontCamera],
        };
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([obamify, spin]);
        var initialSettings = new SlabCamSettings(
            AspectRatio: "1:1",
            ResolutionPreset: "1920x1920",
            TargetFps: 240,
            BitrateMbps: 24,
            VideoCodec: "av1",
            Decoder: DecoderBackend.Cuda,
            CameraFacing: "front",
            Portrait: true,
            Mirror: true,
            Flip180: true,
            Torch: true,
            Zoom: 2.5,
            Crop: new CropRect(0.1, 0.2, 0.5, 0.6),
            CropLockAspect: false
        );

        using var vm = new MainWindowViewModel(
            discovery,
            new FakeVirtualCameraSetup(),
            pipeline,
            spin,
            obamify,
            new Labels(),
            new NullSink(),
            autoProbe: true,
            initialSettings: initialSettings
        );

        Assert.Equal("1920x1920", vm.ResolutionPreset);
        await vm.RefreshDevicesAsync();

        Assert.Equal("front", vm.SelectedCameraFacing);
        Assert.Equal("1", vm.SelectedCamera?.Id);
        Assert.Equal("1:1", vm.AspectRatio);
        Assert.Equal("1920x1920", vm.ResolutionPreset);
        Assert.Equal(240, vm.TargetFps);
        Assert.Equal("av1", vm.VideoCodec);
        Assert.Equal(DecoderBackend.Cuda, vm.Decoder);
        Assert.Equal(2.5, vm.Zoom, 3);

        Assert.False(vm.ComputerVision);
        Assert.Equal(initialSettings, vm.CaptureSettings());
    }

    [Fact]
    public async Task ScanningTheQrCodePairsAndWaitsForThePhoneToConnect()
    {
        var adb = new FakeDiscoveryService { DevicesAfterPairing = [WirelessPhone] };
        var pairing = new AdbPairingViewModel(adb, new Labels());
        // Another phone on the network showing its pairing screen must not be paired with.
        adb.MdnsServices = () =>
            [
                new("adb-OTHER-x1", MdnsService.PairingType, "10.0.0.9:40000"),
                new(pairing.Code.ServiceName, MdnsService.PairingType, "10.0.0.5:37123"),
            ];
        bool paired = false;
        pairing.Paired += () => paired = true;

        await pairing.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(paired);
        Assert.Equal([("10.0.0.5:37123", pairing.Code.Password)], adb.PairCalls);
    }

    [Fact]
    public async Task AFailedPairingRenewsTheCodeAndSaysWhy()
    {
        using var stop = new CancellationTokenSource();
        var adb = new FakeDiscoveryService
        {
            PairResult = (false, "Failed: Wrong password or connection was dropped."),
            OnPair = stop.Cancel,
        };
        var pairing = new AdbPairingViewModel(adb, new Labels());
        AdbPairingCode first = pairing.Code;
        adb.MdnsServices = () =>
            [new(first.ServiceName, MdnsService.PairingType, "10.0.0.5:37123")];
        bool paired = false;
        pairing.Paired += () => paired = true;

        await pairing.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(paired);
        Assert.NotEqual(first, pairing.Code);
        Assert.Contains("Wrong password", pairing.Status);
    }

    [Fact]
    public async Task APhoneShowingItsPairingCodeFillsInItsAddress()
    {
        using var stop = new CancellationTokenSource();
        var adb = new FakeDiscoveryService();
        adb.MdnsServices = () =>
        {
            stop.Cancel();
            return
            [
                new("adb-R5CX-AbCdEf", "_adb-tls-connect._tcp", "10.0.0.7:41000"),
                new("adb-R5CX-GhIjKl", MdnsService.PairingType, "10.0.0.7:39999"),
            ];
        };
        var pairing = new AdbPairingViewModel(adb, new Labels());

        await pairing.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("10.0.0.7:39999", pairing.Address);
        Assert.Empty(adb.PairCalls);
    }

    [Fact]
    public async Task PairingByCodeUsesWhatTheUserTyped()
    {
        var adb = new FakeDiscoveryService { DevicesAfterPairing = [WirelessPhone] };
        var pairing = new AdbPairingViewModel(adb, new Labels());
        bool paired = false;
        pairing.Paired += () => paired = true;

        Assert.False(pairing.PairWithCodeCommand.CanExecute(null));
        (pairing.Address, pairing.PairingCode) = (" 10.0.0.5:41234 ", "123456");
        await pairing.PairWithCodeCommand.ExecuteAsync(null);

        Assert.True(paired);
        Assert.Equal([("10.0.0.5:41234", "123456")], adb.PairCalls);
    }

    [Fact]
    public void AMissingVisionRuntimeSaysWhatToInstallOnWindows()
    {
        var labels = new Labels();
        // How ONNX Runtime reports its native library failing to load.
        var error = new TypeInitializationException(
            "Microsoft.ML.OnnxRuntime.NativeMethods",
            new DllNotFoundException("Unable to load 'onnxruntime'")
        );

        Assert.Equal(
            OperatingSystem.IsWindows()
                ? labels.VisionNeedsVcRuntime
                : string.Format(labels.VisionFailed, "Unable to load 'onnxruntime'"),
            MainWindowViewModel.VisionFailedText(error, labels)
        );
    }

    [Fact]
    public void OnlyChangedTuningIsSavedSoNewDefaultsStillApply()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            new EffectPipeline([obamify, spin]),
            spin,
            obamify,
            new Labels(),
            new NullSink(),
            autoProbe: false,
            initialSettings: new SlabCamSettings(
                EffectTuning: new() { ["slap.minTravel"] = 0.6, ["no.longer.exists"] = 3 }
            )
        );
        TuningParameter[] all = [.. vm.TuningGroups.SelectMany(g => g.Parameters)];
        TuningParameter travel = all.Single(p => p.Key == "slap.minTravel");

        Assert.Equal(0.6, travel.Value);
        Assert.Equal(
            new Dictionary<string, double> { ["slap.minTravel"] = 0.6 },
            vm.CaptureSettings().EffectTuning
        );

        travel.Value = travel.Default;
        Assert.Null(vm.CaptureSettings().EffectTuning);
        Assert.All(all, p => Assert.Equal(p.Default, p.Value));
    }

    [Fact]
    public void HidePreviewIsRememberedAndMovesTheStatusToTheSidebar()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            new EffectPipeline([obamify, spin]),
            spin,
            obamify,
            new Labels(),
            new NullSink(),
            autoProbe: false,
            initialSettings: new SlabCamSettings(HidePreview: true)
        );

        Assert.True(vm.HidePreview);
        Assert.False(vm.ShowSidebarStatus);
        vm.IsStreaming = true;
        Assert.True(vm.ShowSidebarStatus);
        vm.HidePreview = false;
        Assert.False(vm.ShowSidebarStatus);
        Assert.False(vm.CaptureSettings().HidePreview);
    }

    [Fact]
    public void ComputerVisionIsOffByDefaultAndSwitchesItsEffectsOff()
    {
        var obamify = new ObamifyEffect();
        var spin = new SpinThatShitEffect();
        var tracker = new SlabCam.Vision.VisionTracker();
        var vision = VisionEffects.Create(tracker);
        using var vm = new MainWindowViewModel(
            new FakeDiscoveryService(),
            new FakeVirtualCameraSetup(),
            new EffectPipeline([obamify, spin]),
            spin,
            obamify,
            new Labels(),
            new NullSink(),
            vision,
            autoProbe: false,
            initialSettings: new SlabCamSettings(ComputerVision: true)
        );
        Assert.True(vm.ComputerVision);
        Assert.False(new SlabCamSettings().ComputerVision);

        vm.FaceFollow = vm.BigHead = vm.SlapToSpin = vm.ShowTracking = true;
        vision.DealWithIt.Trigger();
        Assert.True(vision.FaceFollow.Enabled && vision.Slap.Enabled && vision.Tracking.Enabled);

        vm.ComputerVision = false;
        Assert.False(vm.FaceFollow || vm.BigHead || vm.SlapToSpin || vm.ShowTracking);
        Assert.False(vision.FaceFollow.Enabled || vision.BigHead.Enabled || vision.Slap.Enabled);
        Assert.False(vision.DealWithIt.IsOn);
        Assert.False(vm.CaptureSettings().ComputerVision);
    }

    [Theory]
    [InlineData(1148, 728, false)] // default landscape window
    [InlineData(848, 548, false)] // landscape above narrow threshold
    [InlineData(941, 1354, true)] // portrait tile (e.g. 973x1386)
    [InlineData(1248, 1368, true)] // half-screen 1440p portrait tile
    [InlineData(760, 668, true)] // narrow landscape
    [InlineData(0, 0, false)] // unmeasured layout
    public void ShouldStackLayoutFollowsPortraitAndNarrowBounds(
        double width,
        double height,
        bool expected
    )
    {
        Assert.Equal(expected, MainWindow.ShouldStackLayout(width, height));
    }
}
