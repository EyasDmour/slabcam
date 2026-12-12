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
    }
}
