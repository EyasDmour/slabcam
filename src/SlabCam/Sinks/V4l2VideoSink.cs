using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SlabCam.Models;
using SlabCam.Processing;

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

    private readonly FrameProcessor _scaler = new();
    private int _fd = -1;
    private FrameDimensions _sourceDims;
    private FrameDimensions _deviceDims;
    private (int X, int Y, FrameDimensions Size) _fitRect;
    private byte[] _letterboxFrame = [];
    private byte[] _scaledFrame = [];
    private Task<bool>? _consumerCheck;
    private Task? _pipeWireCamera;
    private long _nextConsumerCheckTick;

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

    /// <summary>
    /// Opens the device at the requested size. While another app reads it, v4l2loopback keeps the
    /// old format and still reports success, so frames are letterboxed into that format until the
    /// app lets go.
    /// </summary>
    public SinkOpenResult Open(string devicePath, int width, int height, double fps)
    {
        // Reopening the same device keeps its PipeWire camera, so apps using it aren't cut off.
        if (devicePath == DevicePath)
            CloseDevice();
        else
            Close();
        var requested = new FrameDimensions(width, height);
        if (!requested.IsValid)
            return new SinkOpenError($"Invalid video dimensions: {width}x{height}");

        SinkOpenResult result = Configure(devicePath, requested);
        if (result is SinkOpened)
        {
            DevicePath = devicePath;
            _sourceDims = requested;
        }
        return result;
    }

    public bool WriteFrame(ReadOnlySpan<byte> yuv420)
    {
        if (_fd < 0 || yuv420.Length < _sourceDims.Yuv420Length)
            return false;

        bool letterboxed = _deviceDims != _sourceDims;
        bool ok = letterboxed
            ? WriteWholeFrame(Letterbox(yuv420))
            : WriteWholeFrame(yuv420[.._sourceDims.Yuv420Length]);
        // Only now does the device read as a camera, so only now can PipeWire list it.
        if (ok && _pipeWireCamera is null)
        {
            string device = DevicePath;
            _pipeWireCamera = Task.Run(() => PipeWireCamera.Add(device));
        }
        if (letterboxed)
            RenegotiateWhenConsumersLeave();
        return ok;
    }

    public void Close()
    {
        if (_pipeWireCamera is { } camera)
        {
            _pipeWireCamera = null;
            camera.Wait();
            PipeWireCamera.Remove(DevicePath);
        }
        CloseDevice();
    }

    private void CloseDevice()
    {
        if (_fd >= 0)
        {
            SysClose(_fd);
            _fd = -1;
        }
        DevicePath = string.Empty;
        _sourceDims = default;
        _deviceDims = default;
        _consumerCheck = null;
    }

    public void Dispose() => Close();

    private unsafe SinkOpenResult Configure(string devicePath, FrameDimensions requested)
    {
        int fd = SysOpen(devicePath, O_RDWR | O_CLOEXEC);
        if (fd < 0)
            return new SinkOpenError(
                $"Cannot open {devicePath}: errno {Marshal.GetLastPInvokeError()}"
            );

        V4l2Abi.V4l2Format fmt = default;
        fmt.Type = V4l2Abi.V4l2BufTypeVideoOutput;
        fmt.Width = (uint)requested.Width;
        fmt.Height = (uint)requested.Height;
        fmt.PixelFormat = V4l2Abi.V4l2PixFmtYuv420;
        fmt.Field = V4l2Abi.V4l2FieldNone;
        fmt.BytesPerLine = (uint)requested.Width;
        fmt.SizeImage = (uint)requested.Yuv420Length;

        if (SysIoctl(fd, (nuint)V4l2Abi.VidiocSetFmt, &fmt) < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            SysClose(fd);
            return new SinkOpenError(
                err == EBUSY
                    ? $"{devicePath} is busy in another app (e.g. Discord/OBS) at a different resolution. Close that camera view first, then retry."
                    : $"Failed to configure {devicePath} ({requested.Width}x{requested.Height}): errno {err}"
            );
        }

        var negotiated = new FrameDimensions((int)fmt.Width, (int)fmt.Height);
        bool packedI420 =
            fmt.PixelFormat == V4l2Abi.V4l2PixFmtYuv420
            && fmt.BytesPerLine == fmt.Width
            && negotiated.IsValid;
        if (!packedI420)
        {
            SysClose(fd);
            return new SinkOpenError(
                $"{devicePath} is locked by another app to a format SlabCam cannot write ({fmt.Width}x{fmt.Height}). Close that camera view first, then retry."
            );
        }

        _fd = fd;
        _deviceDims = negotiated;
        if (negotiated != requested)
        {
            PrepareLetterbox(requested, negotiated);
        }
        else
        {
            _letterboxFrame = [];
            _scaledFrame = [];
        }
        TraceFormatNegotiated(devicePath, requested, negotiated);
        return new SinkOpened();
    }

    /// <summary>
    /// One write() per frame: v4l2loopback treats every write as a whole frame and truncates it to
    /// the buffer size, so a partial or oversized write shows up as a corrupted (green) frame.
    /// </summary>
    private unsafe bool WriteWholeFrame(ReadOnlySpan<byte> frame)
    {
        fixed (byte* ptr = frame)
        {
            while (true)
            {
                nint written = SysWrite(_fd, ptr, (nuint)frame.Length);
                if (written >= 0)
                    return written == frame.Length;
                if (Marshal.GetLastPInvokeError() != EINTR)
                    return false;
            }
        }
    }

    private void PrepareLetterbox(FrameDimensions source, FrameDimensions device)
    {
        var (x, y, w, h) = VirtualCamFrameBlitter.ComputeEvenFitRect(
            source.Width,
            source.Height,
            device.Width,
            device.Height
        );
        _fitRect = (x, y, new FrameDimensions(w, h));

        if (_letterboxFrame.Length < device.Yuv420Length)
            _letterboxFrame = new byte[device.Yuv420Length];
        if (_scaledFrame.Length < _fitRect.Size.Yuv420Length)
            _scaledFrame = new byte[_fitRect.Size.Yuv420Length];

        // Studio black: Y=16, U=V=128 (zeroed chroma would render green).
        Span<byte> frame = _letterboxFrame.AsSpan(0, device.Yuv420Length);
        frame[..device.YPlaneLength].Fill(16);
        frame[device.YPlaneLength..].Fill(128);
    }

    private ReadOnlySpan<byte> Letterbox(ReadOnlySpan<byte> source)
    {
        FrameDimensions inner = _fitRect.Size;
        Span<byte> scaled = _scaledFrame.AsSpan(0, inner.Yuv420Length);
        _scaler.TransformYuv420(source, _sourceDims, scaled, inner, FrameTransform.Identity);

        Span<byte> dst = _letterboxFrame.AsSpan(0, _deviceDims.Yuv420Length);
        int dstChromaOffset = _deviceDims.YPlaneLength;
        int srcChromaOffset = inner.YPlaneLength;

        CopyPlane(
            scaled,
            inner.Width,
            inner.Height,
            dst,
            _deviceDims.Width,
            _fitRect.X,
            _fitRect.Y
        );
        for (int plane = 0; plane < 2; plane++)
        {
            CopyPlane(
                scaled[(srcChromaOffset + plane * inner.ChromaPlaneLength)..],
                inner.ChromaWidth,
                inner.ChromaHeight,
                dst[(dstChromaOffset + plane * _deviceDims.ChromaPlaneLength)..],
                _deviceDims.ChromaWidth,
                _fitRect.X / 2,
                _fitRect.Y / 2
            );
        }
        return dst;
    }

    private static void CopyPlane(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        Span<byte> dst,
        int dstStride,
        int offsetX,
        int offsetY
    )
    {
        for (int row = 0; row < height; row++)
            src.Slice(row * width, width)
                .CopyTo(dst.Slice((offsetY + row) * dstStride + offsetX, width));
    }

    /// <summary>
    /// While letterboxing, checks about once a second (off the frame path) whether any other
    /// process still has the device open; once none does, reopens it at the source size.
    /// </summary>
    private void RenegotiateWhenConsumersLeave()
    {
        if (_consumerCheck is { IsCompleted: true } check)
        {
            _consumerCheck = null;
            if (check.Result)
                return;

            string device = DevicePath;
            FrameDimensions source = _sourceDims;
            Open(device, source.Width, source.Height, 0);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_consumerCheck is null && now >= _nextConsumerCheckTick)
        {
            _nextConsumerCheckTick = now + Stopwatch.Frequency;
            string device = DevicePath;
            _consumerCheck = Task.Run(() => HasOtherOpeners(device));
        }
    }

    /// <summary>Whether a process other than this one has <paramref name="devicePath"/> open.</summary>
    internal static bool HasOtherOpeners(string devicePath, string procRoot = "/proc")
    {
        int self = Environment.ProcessId;
        foreach (string pidDir in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(pidDir), out int pid) || pid == self)
                continue;

            try
            {
                foreach (
                    string fd in Directory.EnumerateFileSystemEntries(Path.Combine(pidDir, "fd"))
                )
                {
                    if (
                        string.Equals(
                            new FileInfo(fd).LinkTarget,
                            devicePath,
                            StringComparison.Ordinal
                        )
                    )
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Process exited or belongs to another user.
            }
        }
        return false;
    }

    partial void TraceFormatNegotiated(
        string devicePath,
        FrameDimensions requested,
        FrameDimensions negotiated
    );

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
