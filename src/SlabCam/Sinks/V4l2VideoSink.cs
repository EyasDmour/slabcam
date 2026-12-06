using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SlabCam.Services;

namespace SlabCam.Sinks;

internal static class V4l2Abi
{
    // Verified against <linux/videodev2.h> on x86_64 Linux.
    internal const int V4l2FormatSize = 208;
    internal const ulong VidiocSetFmt = 0xC0D05605UL;
    internal const uint V4l2BufTypeVideoOutput = 2;
    internal const uint V4l2PixFmtYuv420 = 0x32315559; // 'Y' 'U' '1' '2'
    internal const uint V4l2FieldNone = 1;

    [StructLayout(LayoutKind.Explicit, Size = V4l2FormatSize)]
    internal struct V4l2Format
    {
        [FieldOffset(0)]
        public uint Type;

        [FieldOffset(8)]
        public uint Width;

        [FieldOffset(12)]
        public uint Height;

        [FieldOffset(16)]
        public uint PixelFormat;

        [FieldOffset(20)]
        public uint Field;

        [FieldOffset(24)]
        public uint BytesPerLine;

        [FieldOffset(28)]
        public uint SizeImage;
    }
}

[SupportedOSPlatform("linux")]
public sealed partial class V4l2VideoSink : IVideoSink
{
    private const int O_RDWR = 2;
    private const int O_CLOEXEC = 0x80000;
    private const int EINTR = 4;
    private const int EBUSY = 16;

    private int _fd = -1;
    private bool _writeFailureLogged;

    public bool IsOpen => _fd >= 0;
    public string DevicePath { get; private set; } = string.Empty;

    public static string FindVirtualDevice(string sysfsRoot = "/sys/class/video4linux")
    {
        if (!Directory.Exists(sysfsRoot))
            return string.Empty;

        string[] entries;
        try
        {
            entries = Directory.GetDirectories(sysfsRoot, "video*");
            Array.Sort(entries, StringComparer.Ordinal);
        }
        catch
        {
            return string.Empty;
        }

        string fallbackPhoneCamera = string.Empty;
        foreach (string dir in entries)
        {
            string namePath = Path.Combine(dir, "name");
            if (!File.Exists(namePath))
                continue;

            try
            {
                string card = File.ReadAllText(namePath).Trim();
                string dev = "/dev/" + Path.GetFileName(dir);
                if (card == "SlabCam")
                    return dev;
                if (card == "PhoneCamera" && fallbackPhoneCamera.Length == 0)
                    fallbackPhoneCamera = dev;
            }
            catch
            {
                // Ignore unreadable sysfs entries.
            }
        }

        return fallbackPhoneCamera;
    }

    public static int FindFreeVideoNumber(
        string devRoot = "/dev",
        string sysfsRoot = "/sys/class/video4linux"
    )
    {
        for (int nr = 2; nr <= 63; nr++)
        {
            string suffix = $"video{nr}";
            if (
                !File.Exists(Path.Combine(devRoot, suffix))
                && !Directory.Exists(Path.Combine(devRoot, suffix))
                && !File.Exists(Path.Combine(sysfsRoot, suffix))
                && !Directory.Exists(Path.Combine(sysfsRoot, suffix))
            )
            {
                return nr;
            }
        }
        return -1;
    }

    public static bool IsLoopbackModuleLoaded(string procModules = "/proc/modules")
    {
        if (!File.Exists(procModules))
            return false;

        try
        {
            foreach (string line in File.ReadLines(procModules))
            {
                if (line.StartsWith("v4l2loopback ", StringComparison.Ordinal))
                    return true;
            }
        }
        catch
        {
            // Ignore read failure.
        }
        return false;
    }

    public unsafe bool Open(string devicePath, int width, int height, double fps, out string? error)
    {
        Close();
        error = null;
        if (width <= 0 || height <= 0)
        {
            error = $"Invalid video dimensions: {width}x{height}";
            return false;
        }

        int fd = SysOpen(devicePath, O_RDWR | O_CLOEXEC);
        if (fd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            error = $"Cannot open {devicePath}: errno {err}";
            AppLog.Error("V4l2Sink", error);
            return false;
        }

        V4l2Abi.V4l2Format fmt = default;
        fmt.Type = V4l2Abi.V4l2BufTypeVideoOutput;
        fmt.Width = (uint)width;
        fmt.Height = (uint)height;
        fmt.PixelFormat = V4l2Abi.V4l2PixFmtYuv420;
        fmt.Field = V4l2Abi.V4l2FieldNone;
        fmt.BytesPerLine = (uint)width;
        fmt.SizeImage = (uint)(width * height * 3 / 2);

        if (SysIoctl(fd, (nuint)V4l2Abi.VidiocSetFmt, &fmt) < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            SysClose(fd);
            error =
                err == EBUSY
                    ? $"{devicePath} is busy in another app (e.g. Discord/OBS) at a different resolution. Close that camera view first, then retry."
                    : $"Failed to configure {devicePath} ({width}x{height}): errno {err}";
            AppLog.Error("V4l2Sink", error);
            return false;
        }

        _fd = fd;
        _writeFailureLogged = false;
        DevicePath = devicePath;
        AppLog.Info(
            "V4l2Sink",
            string.Create(
                CultureInfo.InvariantCulture,
                $"Open({devicePath}, {width}x{height} @{fps:F1}fps) ok fd={fd}"
            )
        );
        return true;
    }

    public unsafe bool WriteFrame(ReadOnlySpan<byte> yuv420)
    {
        if (_fd < 0 || yuv420.IsEmpty)
            return false;

        fixed (byte* ptr = yuv420)
        {
            int offset = 0;
            int remaining = yuv420.Length;
            while (remaining > 0)
            {
                nint written = SysWrite(_fd, ptr + offset, (nuint)remaining);
                if (written < 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == EINTR)
                        continue;
                    if (!_writeFailureLogged)
                    {
                        _writeFailureLogged = true;
                        AppLog.Error(
                            "V4l2Sink",
                            $"WriteFrame failed on {DevicePath}: errno {err} len={yuv420.Length}"
                        );
                    }
                    return false;
                }
                offset += (int)written;
                remaining -= (int)written;
            }
        }
        return true;
    }

    public void Close()
    {
        if (_fd >= 0)
        {
            AppLog.Info("V4l2Sink", $"Close({DevicePath}) fd={_fd}");
            SysClose(_fd);
            _fd = -1;
        }
        DevicePath = string.Empty;
    }

    public void Dispose() => Close();

    [LibraryImport(
        "libc",
        EntryPoint = "open",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf8
    )]
    private static partial int SysOpen(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static unsafe partial int SysIoctl(int fd, nuint request, V4l2Abi.V4l2Format* arg);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint SysWrite(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int SysClose(int fd);
}
