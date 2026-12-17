using System.Runtime.InteropServices;
using SlabCam.Discovery;
using SlabCam.Models;
using SlabCam.Sinks;
using SlabCam.Streaming;
using Xunit;

namespace SlabCam.Tests;

public sealed class V4l2AndDiscoveryTests
{
    [Fact]
    public void MdnsServicesParseWhetherAdbUsesTabsOrAlignedColumns()
    {
        // Newer adb separates columns with tabs, older adb pads them, and Windows ends lines with CRLF.
        string output =
            "List of discovered mdns services\r\n"
            + "adb-68260DLKY001UE-5prclA\t_adb-tls-connect._tcp\t10.11.41.21:38937\r\n"
            + "studio-g@<xeYnap/          _adb-tls-pairing._tcp  192.168.86.39:55861\r\n";

        Assert.Equal(
            [
                new MdnsService(
                    "adb-68260DLKY001UE-5prclA",
                    "_adb-tls-connect._tcp",
                    "10.11.41.21:38937"
                ),
                new MdnsService(
                    "studio-g@<xeYnap/",
                    MdnsService.PairingType,
                    "192.168.86.39:55861"
                ),
            ],
            AdbDiscoveryService.ParseMdnsServices(output)
        );
        Assert.Empty(AdbDiscoveryService.ParseMdnsServices("ERROR: mdns discovery disabled"));
    }

    [Fact]
    public void PairOutputSaysWhetherItWorkedInPlainWords()
    {
        Assert.Equal(
            (true, "Successfully paired to 10.0.0.5:37123 [guid=adb-R5CX-AbCdEf]"),
            AdbDiscoveryService.ParsePairOutput(
                "Successfully paired to 10.0.0.5:37123 [guid=adb-R5CX-AbCdEf]\n"
            )
        );
        // As adb prints them, starting its server first when it isn't running.
        Assert.Equal(
            (false, "Wrong password or connection was dropped"),
            AdbDiscoveryService.ParsePairOutput(
                "* daemon started successfully\nFailed: Wrong password or connection was dropped.\n"
            )
        );
        Assert.Equal(
            (false, "protocol fault (couldn't read status message): Success"),
            AdbDiscoveryService.ParsePairOutput(
                "error: protocol fault (couldn't read status message): Success\r\n"
            )
        );
        Assert.Equal((false, ""), AdbDiscoveryService.ParsePairOutput(""));
    }

    [Fact]
    public void ThePipeWireCameraPointsAtTheLoopbackAndOutlivesPwCli()
    {
        Assert.Equal("slabcam-video10", PipeWireCamera.NodeName("/dev/video10"));
        string props = PipeWireCamera.NodeProperties("/dev/video10");
        Assert.Contains("factory.name=api.v4l2.source", props);
        Assert.Contains("api.v4l2.path=\"/dev/video10\"", props);
        Assert.Contains("node.name=\"slabcam-video10\"", props);
        Assert.Contains("media.class=Video/Source", props);
        Assert.Contains("object.linger=true", props);
    }

    [Fact]
    public void PairingQrCodeIsInAndroidsWirelessDebuggingFormat()
    {
        AdbPairingCode code = AdbPairingCode.Create();

        Assert.Matches(@"^WIFI:T:ADB;S:slabcam-[A-Za-z0-9]{8};P:[A-Za-z0-9]{12};;$", code.QrText);
        Assert.NotEqual(code, AdbPairingCode.Create());
    }

    [Fact]
    public void LinuxV4l2FormatAbiMatchesKernelLayout()
    {
        Assert.Equal(208, Marshal.SizeOf<V4l2Abi.V4l2Format>());
        Assert.Equal(0, (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.Type)));
        Assert.Equal(
            8,
            (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.Width))
        );
        Assert.Equal(
            12,
            (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.Height))
        );
        Assert.Equal(
            16,
            (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.PixelFormat))
        );
        Assert.Equal(
            20,
            (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.Field))
        );
        Assert.Equal(
            24,
            (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.BytesPerLine))
        );
        Assert.Equal(
            28,
            (int)Marshal.OffsetOf<V4l2Abi.V4l2Format>(nameof(V4l2Abi.V4l2Format.SizeImage))
        );
        Assert.Equal(0xC0D05605UL, V4l2Abi.VidiocSetFmt);
    }

    [Fact]
    public void V4l2SysfsAndProcDiscoveryHelpers()
    {
        if (!OperatingSystem.IsLinux())
            return;

        string temp = Path.Combine(
            Path.GetTempPath(),
            "slabcam-test-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            Directory.CreateDirectory(Path.Combine(temp, "sysfs", "video0"));
            Directory.CreateDirectory(Path.Combine(temp, "sysfs", "video3"));
            Directory.CreateDirectory(Path.Combine(temp, "sysfs", "video4"));
            Directory.CreateDirectory(Path.Combine(temp, "dev"));

            File.WriteAllText(Path.Combine(temp, "sysfs", "video0", "name"), "Integrated Camera\n");
            File.WriteAllText(Path.Combine(temp, "sysfs", "video3", "name"), "PhoneCamera\n");
            File.WriteAllText(Path.Combine(temp, "sysfs", "video4", "name"), "SlabCam\n");
            File.WriteAllText(Path.Combine(temp, "dev", "video2"), "");
            File.WriteAllText(
                Path.Combine(temp, "proc_modules"),
                "usbcore 123\nv4l2loopback 456 0 - Live 0x0\n"
            );

            Assert.Equal(
                "/dev/video4",
                V4l2VideoSink.FindVirtualDevice(Path.Combine(temp, "sysfs"))
            );
            Assert.Equal(
                5,
                V4l2VideoSink.FindFreeVideoNumber(
                    Path.Combine(temp, "dev"),
                    Path.Combine(temp, "sysfs")
                )
            );
            Assert.True(V4l2VideoSink.IsLoopbackModuleLoaded(Path.Combine(temp, "proc_modules")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AdbAndCameraOutputParsers()
    {
        const string adbOut = """
            List of devices attached
            68260DLKY001UE         device usb:1-1 product:cubs model:Pixel_11 device:cubs
            adb-68260DLKY001UE-5prclA._adb-tls-connect._tcp device product:cubs model:Pixel_11 device:cubs
            """;

        IReadOnlyList<DeviceInfo> devices = AdbDiscoveryService.ParseDevicesOutput(adbOut);
        Assert.Equal(2, devices.Count);
        Assert.False(devices[0].IsWireless);
        Assert.Equal("Pixel 11 (USB)", devices[0].Label);
        Assert.True(devices[1].IsWireless);
        Assert.Equal("Pixel 11 (Wi-Fi)", devices[1].Label);

        const string camOut = """
            [server] INFO: List of cameras:
                --camera-id=0    (back, 4080x3072, fps=[15, 30, 60], zoom-range=[0.6, 30.0])
                --camera-id=1    (front, 2560x1920, fps=[30], zoom-range=[0.7, 2.0])
            """;

        IReadOnlyList<CameraInfo> cams = AdbDiscoveryService.ParseCamerasOutput(camOut);
        Assert.Equal(2, cams.Count);
        Assert.Equal(0.6, cams[0].ZoomMin, 2);
        Assert.Equal(30.0, cams[0].ZoomMax, 2);
        Assert.Equal("front", cams[1].Facing);
    }

    [Fact]
    public void StreamSessionErrorSelectionAndTransientBusyDetection()
    {
        string err = StreamSession.SelectBetterServerError("", "ERROR: Server error");
        Assert.Equal("ERROR: Server error", err);

        // Stack-trace noise should never overwrite a meaningful error.
        err = StreamSession.SelectBetterServerError(
            err,
            "    at com.genymobile.scrcpy.VideoEncoder.encode(VideoEncoder.java:100)"
        );
        Assert.Equal("ERROR: Server error", err);
        err = StreamSession.SelectBetterServerError(err, "... 12 more");
        Assert.Equal("ERROR: Server error", err);

        // Specific CameraAccessException outranks generic ERROR lines and strips "Caused by:".
        err = StreamSession.SelectBetterServerError(
            err,
            "Caused by: android.hardware.camera2.CameraAccessException: MAX_CAMERAS_IN_USE (5): system-wide limit for number of open cameras reached"
        );
        Assert.StartsWith("android.hardware.camera2.CameraAccessException:", err);
        Assert.True(StreamSession.IsTransientCameraBusyError(err));
        Assert.True(StreamSession.IsTransientCameraBusyError("CAMERA_IN_USE"));
        Assert.True(
            StreamSession.IsTransientCameraBusyError(
                "android.os.ServiceSpecificException: getCameraCharacteristics:1535: Unable to retrieve camera characteristics for unknown device 1: No such file or directory (-2) (code 3)"
            )
        );
        Assert.False(
            StreamSession.IsTransientCameraBusyError("Unexpected scrcpy video codec header.")
        );

        // Prefer root cause over Camera capture failed frame warnings and stack-trace lines.
        string disconn = StreamSession.SelectBetterServerError(
            string.Empty,
            "[server] WARN: Camera disconnected"
        );
        disconn = StreamSession.SelectBetterServerError(
            disconn,
            "[server] WARN: Camera capture failed: frame 1050"
        );
        Assert.Equal("[server] WARN: Camera disconnected", disconn);
    }

    [Fact]
    public void ParseCameraSizesAndFilterResolutionsByAspectAndHighSpeed()
    {
        const string camSizesOut = """
            [server] INFO: List of camera sizes:
                --camera-id=0    (back, 4000x3000, fps={15, 24, 30, 60}, zoom-range=[0.6, 30])
                    - 4000x3000
                    - 3840x2160
                    - 4000x2000
                    - 3264x2448
                    - 2688x1512
                    - 1920x1920
                    - 1920x1440
                    - 1920x1080
                    - 1080x1080
                    - 1280x720
                    - 800x600
                    - 640x480
                    - 320x240
                  High speed capture (--camera-high-speed):
                    - 1280x720 (fps={120, 240})
                    - 1920x1080 (fps={120, 240})
                --camera-id=1    (front, 3440x2448, fps={15, 24, 30, 60}, zoom-range=[0.9, 10])
                    - 3440x2448
                    - 3264x2448
                    - 1920x1920
                    - 1920x1440
                    - 1920x1080
                    - 1080x1080
                    - 1280x720
                    - 640x480
            """;

        IReadOnlyList<CameraInfo> cams = AdbDiscoveryService.ParseCamerasOutput(camSizesOut);
        Assert.Equal(2, cams.Count);

        CameraInfo back = cams[0];
        Assert.Equal("0", back.Id);
        Assert.NotNull(back.SupportedFps);
        Assert.Equal([15, 24, 30, 60], back.SupportedFps);
        Assert.NotNull(back.SupportedSizes);
        Assert.Equal(new FrameDimensions(4000, 3000), back.SupportedSizes[0]);
        Assert.NotNull(back.HighSpeedModes);
        Assert.Equal(2, back.HighSpeedModes.Count);
        Assert.Equal(new FrameDimensions(1920, 1080), back.HighSpeedModes[0].Size);
        Assert.Equal([120, 240], back.HighSpeedModes[0].FpsValues);

        CameraInfo front = cams[1];
        Assert.Null(front.HighSpeedModes);
        Assert.Equal([15, 24, 30, 60, 120, 240], VideoPresets.GetSupportedFpsOptions(back));
        Assert.Equal([15, 24, 30, 60], VideoPresets.GetSupportedFpsOptions(front));

        // 1:1 only offers actual 1:1 hardware sizes (no phantom 4K).
        IReadOnlyList<FrameDimensions> oneByOne = VideoPresets.FilterSizesForAspectAndFps(
            back,
            "1:1",
            30
        );
        Assert.Equal([new FrameDimensions(1920, 1920), new FrameDimensions(1080, 1080)], oneByOne);

        // Native on back excludes 1:1, 16:9, and 2:1 sizes and drops tiny <640x360 modes.
        IReadOnlyList<FrameDimensions> backNative = VideoPresets.FilterSizesForAspectAndFps(
            back,
            "native",
            30
        );
        Assert.Contains(new FrameDimensions(4000, 3000), backNative);
        Assert.Contains(new FrameDimensions(1920, 1440), backNative);
        Assert.DoesNotContain(new FrameDimensions(1920, 1920), backNative);
        Assert.DoesNotContain(new FrameDimensions(1920, 1080), backNative);
        Assert.DoesNotContain(new FrameDimensions(320, 240), backNative);

        // Native on front (3440x2448, 1.405) includes both 3440x2448 and 4:3 sizes while excluding 1:1 and 16:9.
        IReadOnlyList<FrameDimensions> frontNative = VideoPresets.FilterSizesForAspectAndFps(
            front,
            "native",
            30
        );
        Assert.Contains(new FrameDimensions(3440, 2448), frontNative);
        Assert.Contains(new FrameDimensions(3264, 2448), frontNative);
        Assert.DoesNotContain(new FrameDimensions(1920, 1920), frontNative);
        Assert.DoesNotContain(new FrameDimensions(1920, 1080), frontNative);

        // 16:9 excludes 2:1 (4000x2000) and 1:1 (1920x1920).
        IReadOnlyList<FrameDimensions> back16x9 = VideoPresets.FilterSizesForAspectAndFps(
            back,
            "16:9",
            30
        );
        Assert.Contains(new FrameDimensions(3840, 2160), back16x9);
        Assert.Contains(new FrameDimensions(2688, 1512), back16x9);
        Assert.Contains(new FrameDimensions(1920, 1080), back16x9);
        Assert.Contains(new FrameDimensions(1280, 720), back16x9);
        Assert.DoesNotContain(new FrameDimensions(4000, 2000), back16x9);
        Assert.DoesNotContain(new FrameDimensions(1920, 1920), back16x9);

        // High-speed FPS returns high-speed sizes regardless of aspect selection.
        IReadOnlyList<FrameDimensions> hs120 = VideoPresets.FilterSizesForAspectAndFps(
            back,
            "1:1",
            120
        );
        Assert.Equal([new FrameDimensions(1920, 1080), new FrameDimensions(1280, 720)], hs120);

        // Best-key mapping and exact-size auto bitrate.
        string[] keys16x9 = back16x9.Select(VideoPresets.FormatExactSizeKey).ToArray();
        string[] keys1x1 = oneByOne.Select(VideoPresets.FormatExactSizeKey).ToArray();
        Assert.Equal("1920x1080", VideoPresets.SelectBestResolutionKey(keys16x9, "1080p"));
        Assert.Equal("3840x2160", VideoPresets.SelectBestResolutionKey(keys16x9, "4k"));
        Assert.Equal("2688x1512", VideoPresets.SelectBestResolutionKey(keys16x9, "1440p"));
        Assert.Equal("1080x1080", VideoPresets.SelectBestResolutionKey(keys1x1, "1920x1080"));
        Assert.Equal("1920x1920", VideoPresets.SelectBestResolutionKey(keys1x1, "3840x2160"));
        Assert.Equal(16, VideoPresets.AutoBitrateMbps("1920x1080"));
        Assert.Equal(32, VideoPresets.AutoBitrateMbps("3840x2160"));
    }

    [Fact]
    public void StreamPriorityBitrateAndEncoderHints()
    {
        Assert.Equal(StreamPriority.Balanced, VideoPresets.ResolvePriority(0, 0));
        Assert.Equal(StreamPriority.FrameRate, VideoPresets.ResolvePriority(240, 0));
        Assert.Equal(StreamPriority.Quality, VideoPresets.ResolvePriority(0, 24));
        Assert.Equal(StreamPriority.Manual, VideoPresets.ResolvePriority(60, 24));

        Assert.Equal(8, VideoPresets.ResolveBitrateMbps("1920x1080", 240, 0, true));
        Assert.Equal(16, VideoPresets.ResolveBitrateMbps("1920x1080", 240, 0, false));
        Assert.Equal(16, VideoPresets.ResolveBitrateMbps("3840x2160", 60, 0, false));
        Assert.Equal(8, VideoPresets.ResolveBitrateMbps("1280x720", 0, 0, true));
        Assert.Equal(8, VideoPresets.ResolveBitrateMbps("1280x720", 240, 0, true));
        Assert.Equal(4, VideoPresets.ResolveBitrateMbps("640x480", 120, 0, true));
        Assert.Equal(24, VideoPresets.ResolveBitrateMbps("1920x1080", 240, 24, true));

        Assert.Null(VideoPresets.BuildVideoCodecOptions(0));
        const string codecOptions = "frame-rate:int=240,operating-rate:int=240,priority:int=0";
        Assert.Equal(codecOptions, VideoPresets.BuildVideoCodecOptions(240));

        var config = new StreamConfig(
            Serial: "68260DLKY001UE",
            ScrcpyVersion: "5.0.1",
            ServerJarPath: string.Empty,
            VirtualDevice: "/dev/video10",
            CameraId: "0",
            CameraFacing: "back",
            AspectRatio: "16:9",
            ResolutionPreset: "1920x1080",
            TargetFps: 240,
            BitrateBps: 8_000_000,
            CaptureOrientation: "",
            InitialZoom: 1.0,
            ZoomMin: 0.6,
            ZoomMax: 30.0,
            InitialTorch: false
        );

        List<string> argsWithOptions = StreamSession.BuildServerArgs(
            config with
            {
                VideoCodecOptions = codecOptions,
            },
            "12345678"
        );
        Assert.Contains($"video_codec_options={codecOptions}", argsWithOptions);
        List<string> argsWithoutOptions = StreamSession.BuildServerArgs(config, "12345678");
        Assert.DoesNotContain(argsWithoutOptions, arg =>
            arg.StartsWith("video_codec_options=", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void BuildServerArgsAv1ConfigStripAndRecoverableErrors()
    {
        var exactConfig = new StreamConfig(
            Serial: "68260DLKY001UE",
            ScrcpyVersion: "5.0.1",
            ServerJarPath: string.Empty,
            VirtualDevice: "/dev/video10",
            CameraId: "0",
            CameraFacing: "back",
            AspectRatio: "1:1",
            ResolutionPreset: "1920x1920",
            TargetFps: 30,
            BitrateBps: 16_000_000,
            CaptureOrientation: "",
            InitialZoom: 1.0,
            ZoomMin: 0.6,
            ZoomMax: 30.0,
            InitialTorch: false,
            VideoCodec: "av1"
        );

        List<string> exactArgs = StreamSession.BuildServerArgs(exactConfig, "12345678");
        Assert.Contains("camera_size=1920x1920", exactArgs);
        Assert.DoesNotContain(exactArgs, a => a.StartsWith("camera_ar=", StringComparison.Ordinal));
        Assert.DoesNotContain(exactArgs, a => a.StartsWith("max_size=", StringComparison.Ordinal));

        var fallbackConfig = exactConfig with
        {
            AspectRatio = "native",
            ResolutionPreset = "1440p",
        };
        List<string> fallbackArgs = StreamSession.BuildServerArgs(fallbackConfig, "12345678");
        Assert.Contains("camera_ar=sensor", fallbackArgs);
        Assert.Contains("max_size=1920", fallbackArgs);
        Assert.DoesNotContain(fallbackArgs, a =>
            a.StartsWith("camera_size=", StringComparison.Ordinal)
        );

        Assert.Equal(
            4,
            IvfFramer.GetAv1ConfigHeaderStripLength([0x81, 0x04, 0x0C, 0x00, 0x0A, 0x0B])
        );
        Assert.Equal(4, IvfFramer.GetAv1ConfigHeaderStripLength([0x81, 0x04, 0x0C, 0x00]));
        Assert.Equal(0, IvfFramer.GetAv1ConfigHeaderStripLength([0x0A, 0x0B, 0x0C, 0x0D]));
        Assert.Equal(0, IvfFramer.GetAv1ConfigHeaderStripLength([0x81, 0x04, 0x0C]));

        Assert.True(
            StreamSession.IsRecoverableCameraDisconnectError("[server] WARN: Camera disconnected")
        );
        Assert.True(StreamSession.IsRecoverableCameraDisconnectError("CAMERA_IN_USE"));
        Assert.False(StreamSession.IsRecoverableCameraDisconnectError(string.Empty));
        Assert.False(StreamSession.IsRecoverableCameraDisconnectError("adb: device not found"));
        // A camera service restart briefly hides every camera; the camera comes back.
        Assert.True(
            StreamSession.IsTransientCameraBusyError("[server] ERROR: Camera with id 1 not found")
        );
        Assert.True(
            StreamSession.IsTransientCameraBusyError(
                "connectHelper: Higher-priority client using camera, ID \"0\" currently unavailable"
            )
        );
        Assert.True(
            StreamSession.IsEncoderConfigurationError(
                "[server] ERROR: Could not create video encoder 'c2.exynos.hevc.encoder' for h265"
            )
        );
        Assert.False(
            StreamSession.IsEncoderConfigurationError("[server] WARN: Camera disconnected")
        );
        Assert.False(StreamSession.IsEncoderConfigurationError(string.Empty));
    }

    [Theory]
    [InlineData(false, "back", false, false, "")]
    [InlineData(false, "back", false, true, "180")]
    [InlineData(false, "back", true, false, "flip0")]
    [InlineData(false, "back", true, true, "flip180")]
    [InlineData(true, "back", false, false, "90")]
    [InlineData(true, "back", false, true, "270")]
    [InlineData(true, "back", true, false, "flip270")]
    [InlineData(true, "back", true, true, "flip90")]
    [InlineData(true, "front", false, false, "270")]
    [InlineData(true, "front", false, true, "90")]
    [InlineData(true, "front", true, false, "flip90")]
    [InlineData(true, "front", true, true, "flip270")]
    public void BuildCaptureOrientationComposesPortraitFlipAndMirror(
        bool portrait,
        string cameraFacing,
        bool mirror,
        bool flip180,
        string expected
    )
    {
        string orient = VideoPresets.BuildCaptureOrientation(
            portrait,
            cameraFacing,
            mirror,
            flip180
        );
        Assert.Equal(expected, orient);
    }

    [Fact]
    public void BuildServerArgsFormatsCaptureOrientationAndOmitsDefault()
    {
        var baseConfig = new StreamConfig(
            Serial: "68260DLKY001UE",
            ScrcpyVersion: "5.0.1",
            ServerJarPath: string.Empty,
            VirtualDevice: "/dev/video10",
            CameraId: "0",
            CameraFacing: "back",
            AspectRatio: "16:9",
            ResolutionPreset: "1920x1080",
            TargetFps: 30,
            BitrateBps: 8_000_000,
            CaptureOrientation: "",
            InitialZoom: 1.0,
            ZoomMin: 0.6,
            ZoomMax: 30.0,
            InitialTorch: false
        );

        Assert.DoesNotContain(StreamSession.BuildServerArgs(baseConfig, "12345678"), a =>
            a.StartsWith("capture_orientation=", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(
            StreamSession.BuildServerArgs(baseConfig with { CaptureOrientation = "0" }, "12345678"),
            a => a.StartsWith("capture_orientation=", StringComparison.Ordinal)
        );
        Assert.Contains(
            "capture_orientation=flip0",
            StreamSession.BuildServerArgs(
                baseConfig with
                {
                    CaptureOrientation = "flip0",
                },
                "12345678"
            )
        );
    }
}
