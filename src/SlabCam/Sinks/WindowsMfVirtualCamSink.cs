using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SlabCam.Sinks;

/// <summary>
/// Windows 11 native Media Foundation (<c>MFCreateVirtualCamera</c>) video sink.
/// Exposes SlabCam directly to the Windows Camera Frame Server as <c>"SlabCam"</c> —
/// visible to Windows Camera, Teams, Discord, Chrome/Edge/Firefox, Zoom, OBS, and DirectShow
/// apps with zero OBS Studio dependency.
///
/// Note on Windows 10: <c>MFCreateVirtualCamera</c> was introduced in Windows 11 (Build 22000).
/// Windows 10 support can be added in the future either via a standalone userspace DirectShow
/// filter (e.g. <c>tshino/softcam</c> or <c>UnityCapture</c>) or by restoring OBS as a Windows 10 fallback.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsMfVirtualCamSink : IVideoSink
{
    private const uint MfVersion = 0x00020070u; // (MF_SDK_VERSION=2 << 16) | MF_API_VERSION=0x70
    private const int MfVirtualCameraTypeSoftwareCameraSource = 0;
    private const int MfVirtualCameraLifetimeSession = 0;
    private const int MfVirtualCameraAccessCurrentUser = 0;

    // Verified vtable slot indices for IMFVirtualCamera (: IMFAttributes (30 methods) : IUnknown (3 methods)):
    internal const int VtblRelease = 2;
    internal const int VtblStart = 36;
    internal const int VtblStop = 37;
    internal const int VtblRemove = 38;

    private static readonly Lock VirtualCamLock = new();
    private static nint s_virtualCameraPtr;
    private static bool s_mfStarted;
    private static bool s_exitHooked;

    private FileStream? _fileStream;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private unsafe byte* _basePtr;
    private unsafe VirtualCamSharedHeader* _header;
    private int _width;
    private int _height;
    private long _frameSeq;
    private long _sessionWritten;

    // 1-second producer telemetry
    private long _statsWindowTick;
    private long _lastWriteTick;
    private int _statsWritten;
    private int _statsFailed;
    private double _statsConvertSumMs;
    private double _statsConvertMaxMs;
    private double _statsMaxGapMs;

    public unsafe bool IsOpen => _header != null;
    public string DevicePath { get; private set; } = string.Empty;

    public static bool EnsureVirtualCameraStarted(out string? error)
    {
        error = null;
        if (!WindowsVirtualCamInstaller.IsWindows11OrGreater())
        {
            error = WindowsVirtualCamInstaller.UnsupportedOsMessage;
            return false;
        }

        if (!WindowsVirtualCamInstaller.IsRegistered())
        {
            error =
                "SlabCam Virtual Camera is not registered yet. Re-run the installer or click Start to register it.";
            return false;
        }

        lock (VirtualCamLock)
        {
            if (s_virtualCameraPtr != 0)
            {
                return true;
            }

            if (!s_mfStarted)
            {
                int hrStartup = MFStartup(MfVersion, 0);
                if (hrStartup < 0)
                {
                    error = $"MFStartup failed (0x{hrStartup:X8}).";
                    return false;
                }
                s_mfStarted = true;
            }

            string sourceClsid = VirtualCamProtocol.ClsidGuid.ToString("B");
            long t0 = Stopwatch.GetTimestamp();
            int hrCreate = MFCreateVirtualCamera(
                MfVirtualCameraTypeSoftwareCameraSource,
                MfVirtualCameraLifetimeSession,
                MfVirtualCameraAccessCurrentUser,
                VirtualCamProtocol.FriendlyName,
                sourceClsid,
                0,
                0,
                out nint vcam
            );
            double createMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            if (hrCreate < 0 || vcam == 0)
            {
                error =
                    $"MFCreateVirtualCamera failed (0x{hrCreate:X8}). Ensure SlabCam Virtual Camera is registered.";
                return false;
            }

            long tStart = Stopwatch.GetTimestamp();
            int hrStart = InvokeStart(vcam);
            double startMs = Stopwatch.GetElapsedTime(tStart).TotalMilliseconds;

            if (hrStart < 0)
            {
                int hrRem = InvokeRemove(vcam);
                uint refs = InvokeRelease(vcam);

                error =
                    hrStart == unchecked((int)0x80070005)
                        ? "MFVirtualCamera.Start returned E_ACCESSDENIED (0x80070005). Check Windows Camera privacy settings and re-register SlabCam Virtual Camera."
                        : $"IMFVirtualCamera.Start failed (0x{hrStart:X8}).";
                return false;
            }

            s_virtualCameraPtr = vcam;
            if (!s_exitHooked)
            {
                s_exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownVirtualCamera();
            }

            return true;
        }
    }

    public static void ShutdownVirtualCamera()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (VirtualCamLock)
        {
            if (s_virtualCameraPtr != 0)
            {
                nint ptr = s_virtualCameraPtr;
                s_virtualCameraPtr = 0;
                int hrRemove = InvokeRemove(ptr);
                uint refs = InvokeRelease(ptr);
            }

            if (s_mfStarted)
            {
                s_mfStarted = false;
                int hrSd = MFShutdown();
            }
        }
    }

    public unsafe SinkOpenResult Open(string devicePath, int width, int height, double fps)
    {
        Close();

        if (
            width <= 0
            || height <= 0
            || (width & 1) != 0
            || (height & 1) != 0
            || width > VirtualCamProtocol.MaxFrameWidth
            || height > VirtualCamProtocol.MaxFrameHeight
            || VirtualCamProtocol.Nv12ByteSize(width, height) > VirtualCamProtocol.SlotStrideBytes
        )
        {
            return new SinkOpenError(
                $"Invalid video dimensions: {width}x{height} (max {VirtualCamProtocol.MaxFrameWidth}x{VirtualCamProtocol.MaxFrameHeight})"
            );
        }

        if (!EnsureVirtualCameraStarted(out string? startErr))
            return new SinkOpenError(startErr ?? "Could not start Windows Virtual Camera.");

        try
        {
            Directory.CreateDirectory(VirtualCamProtocol.ProgramDataDir);
            _fileStream = new FileStream(
                VirtualCamProtocol.SharedFramePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete
            );

            if (_fileStream.Length < VirtualCamProtocol.TotalMappingBytes)
                _fileStream.SetLength(VirtualCamProtocol.TotalMappingBytes);

            _mmf = MemoryMappedFile.CreateFromFile(
                _fileStream,
                mapName: null,
                capacity: VirtualCamProtocol.TotalMappingBytes,
                MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None,
                leaveOpen: false
            );

            _accessor = _mmf.CreateViewAccessor(
                0,
                VirtualCamProtocol.TotalMappingBytes,
                MemoryMappedFileAccess.ReadWrite
            );
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref _basePtr);
        }
        catch (Exception ex)
        {
            Close();
            return new SinkOpenError(
                $"Failed to open SlabCam shared frame buffer ({VirtualCamProtocol.SharedFramePath}): {ex.Message}"
            );
        }

        _header = (VirtualCamSharedHeader*)_basePtr;
        uint effectiveFps = (uint)Math.Clamp((int)Math.Round(fps > 1.0 ? fps : 30.0), 1, 120);

        Volatile.Write(ref _header->State, VirtualCamProtocol.StateStarting);
        Volatile.Write(ref _header->Magic, VirtualCamProtocol.Magic);
        Volatile.Write(ref _header->Version, VirtualCamProtocol.ProtocolVersion);
        Volatile.Write(ref _header->Width, (uint)width);
        Volatile.Write(ref _header->Height, (uint)height);
        Volatile.Write(ref _header->FpsNum, effectiveFps);
        Volatile.Write(ref _header->FpsDen, 1u);
        Volatile.Write(ref _header->SlotCount, VirtualCamProtocol.SlotCount);
        Volatile.Write(ref _header->SlotStrideBytes, VirtualCamProtocol.SlotStrideBytes);
        Volatile.Write(ref _header->HeartbeatUtcTicks, DateTime.UtcNow.Ticks);

        _frameSeq = Math.Max(0, Volatile.Read(ref _header->FrameSeq));
        _sessionWritten = 0;
        _statsWindowTick = Stopwatch.GetTimestamp();
        _lastWriteTick = 0;
        _statsWritten = 0;
        _statsFailed = 0;
        _statsConvertSumMs = 0;
        _statsConvertMaxMs = 0;
        _statsMaxGapMs = 0;
        _width = width;
        _height = height;
        DevicePath = string.IsNullOrEmpty(devicePath)
            ? VirtualCamProtocol.FriendlyName
            : devicePath;

        return new SinkOpened();
    }

    public unsafe bool WriteFrame(ReadOnlySpan<byte> yuv420)
    {
        if (_header == null || _width <= 0 || _height <= 0)
            return false;

        long nowTick = Stopwatch.GetTimestamp();
        if (_lastWriteTick != 0)
        {
            double gapMs = Stopwatch.GetElapsedTime(_lastWriteTick, nowTick).TotalMilliseconds;
            if (gapMs > _statsMaxGapMs)
                _statsMaxGapMs = gapMs;
        }
        _lastWriteTick = nowTick;

        long nextSeq = _frameSeq + 1;
        int slot = (int)(nextSeq % VirtualCamProtocol.SlotCount);
        byte* dst = _basePtr + VirtualCamProtocol.GetSlotOffset(slot);

        long convStart = Stopwatch.GetTimestamp();
        bool ok = VirtualCamProtocol.ConvertYuv420pToNv12(yuv420, dst, _width, _height);
        double convMs = Stopwatch.GetElapsedTime(convStart).TotalMilliseconds;

        if (!ok)
        {
            _statsFailed++;

            return false;
        }

        // Lock-free seqlock publish: commit NV12 payload to the slot before advancing FrameSeq.
        Thread.MemoryBarrier();
        _frameSeq = nextSeq;
        _sessionWritten++;
        Volatile.Write(ref _header->FrameSeq, nextSeq);
        Volatile.Write(ref _header->HeartbeatUtcTicks, DateTime.UtcNow.Ticks);
        Volatile.Write(ref _header->State, VirtualCamProtocol.StateReady);

        _statsWritten++;
        _statsConvertSumMs += convMs;
        if (convMs > _statsConvertMaxMs)
            _statsConvertMaxMs = convMs;

        double elapsedSec = Stopwatch.GetElapsedTime(_statsWindowTick, nowTick).TotalSeconds;
        if (elapsedSec >= 1.0)
        {
            double avgConv = _statsWritten > 0 ? _statsConvertSumMs / _statsWritten : 0;

            _statsWindowTick = nowTick;
            _statsWritten = 0;
            _statsFailed = 0;
            _statsConvertSumMs = 0;
            _statsConvertMaxMs = 0;
            _statsMaxGapMs = 0;
        }

        return true;
    }

    public unsafe void Close()
    {
        if (_header != null)
        {
            Volatile.Write(ref _header->State, VirtualCamProtocol.StateStopped);
            _header = null;
        }

        if (_basePtr != null && _accessor is not null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _basePtr = null;
        }

        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
        _fileStream?.Dispose();
        _fileStream = null;
        _width = 0;
        _height = 0;
        DevicePath = string.Empty;
    }

    public void Dispose() => Close();

    private static unsafe int InvokeStart(nint vcam)
    {
        nint* vtable = *(nint**)vcam;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[VtblStart];
        return fn(vcam, 0);
    }

    private static unsafe int InvokeRemove(nint vcam)
    {
        nint* vtable = *(nint**)vcam;
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)vtable[VtblRemove];
        return fn(vcam);
    }

    private static unsafe uint InvokeRelease(nint vcam)
    {
        nint* vtable = *(nint**)vcam;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[VtblRelease];
        return fn(vcam);
    }

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint dwFlags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFShutdown();

    [LibraryImport("mfsensorgroup.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateVirtualCamera(
        int type,
        int lifetime,
        int access,
        string friendlyName,
        string sourceId,
        nint categories,
        uint categoryCount,
        out nint virtualCamera
    );
}
