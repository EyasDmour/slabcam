using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SlabCam.Core.Sinks;

[SupportedOSPlatform("windows")]
public sealed partial class ObsVirtualCamSink : IVideoSink
{
    private const string ObsVideoMappingName = "OBSVirtualCamVideo";
    private const string ObsClsidSubKey = @"CLSID\{A3FCE0F5-3493-419F-958A-ABA1250EC20B}";
    private const uint SharedQueueStateStarting = 1;
    private const uint SharedQueueStateReady = 2;
    private const uint SharedQueueStateStopping = 3;
    private const uint FrameHeaderSize = 32;
    private static readonly nint HkeyClassesRoot = unchecked((nint)0x80000000);
    private const uint KeyRead = 0x20019;

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ObsQueueHeader
    {
        public uint WriteIdx;
        public uint ReadIdx;
        public uint State;
        public fixed uint Offsets[3];
        public uint Type;
        public uint Cx;
        public uint Cy;
        public ulong Interval;
        public fixed uint Reserved[8];
    }

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private unsafe byte* _basePtr;
    private unsafe ObsQueueHeader* _header;
    private readonly nint[] _tsPtrs = new nint[3];
    private readonly nint[] _framePtrs = new nint[3];
    private int _width;
    private int _height;

    public unsafe bool IsOpen => _header != null;
    public string DevicePath { get; private set; } = string.Empty;

    public static bool IsObsVirtualCamRegistered()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        int rc = RegOpenKeyExW(HkeyClassesRoot, ObsClsidSubKey, 0, KeyRead, out nint key);
        if (rc == 0)
        {
            _ = RegCloseKey(key);
            return true;
        }
        return false;
    }

    public unsafe bool Open(string devicePath, int width, int height, double fps, out string? error)
    {
        Close();
        error = null;

        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
        {
            error = $"Invalid video dimensions: {width}x{height}";
            return false;
        }

        if (!IsObsVirtualCamRegistered())
        {
            error = "OBS Virtual Camera not found. Install OBS Studio (26+) once to register the virtual camera driver (OBS does not need to stay open).";
            return false;
        }

        try
        {
            using var existing = MemoryMappedFile.OpenExisting(ObsVideoMappingName, MemoryMappedFileRights.Read);
            error = "OBS Virtual Camera is already in use (stop Virtual Camera inside OBS Studio first).";
            return false;
        }
        catch (FileNotFoundException)
        {
            // Available.
        }
        catch (Exception ex)
        {
            error = $"Cannot query OBS Virtual Camera shared memory: {ex.Message}";
            return false;
        }

        uint cx = (uint)width;
        uint cy = (uint)height;
        uint frameSize = cx * cy * 3 / 2;

        uint totalSize = Align32((uint)sizeof(ObsQueueHeader));
        Span<uint> offsets = stackalloc uint[3];
        for (int i = 0; i < 3; i++)
        {
            offsets[i] = totalSize;
            totalSize = Align32(totalSize + frameSize + FrameHeaderSize);
        }

        try
        {
            _mmf = MemoryMappedFile.CreateNew(ObsVideoMappingName, totalSize, MemoryMappedFileAccess.ReadWrite);
            _accessor = _mmf.CreateViewAccessor(0, totalSize, MemoryMappedFileAccess.ReadWrite);
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref _basePtr);
        }
        catch (Exception ex)
        {
            Close();
            error = $"Failed to create OBS Virtual Camera shared memory: {ex.Message}";
            return false;
        }

        _header = (ObsQueueHeader*)_basePtr;
        new Span<byte>(_basePtr, sizeof(ObsQueueHeader)).Clear();
        _header->State = SharedQueueStateStarting;
        _header->Cx = cx;
        _header->Cy = cy;
        double effectiveFps = fps > 1.0 ? fps : 30.0;
        _header->Interval = (ulong)(10_000_000.0 / effectiveFps);
        for (int i = 0; i < 3; i++)
        {
            _header->Offsets[i] = offsets[i];
            byte* slotBase = _basePtr + offsets[i];
            _tsPtrs[i] = (nint)slotBase;
            _framePtrs[i] = (nint)(slotBase + FrameHeaderSize);
        }

        _width = width;
        _height = height;
        DevicePath = string.IsNullOrEmpty(devicePath) ? "OBS Virtual Camera" : devicePath;
        return true;
    }

    public unsafe bool WriteFrame(ReadOnlySpan<byte> yuv420)
    {
        if (_header == null || _width <= 0 || _height <= 0)
            return false;

        int yBytes = _width * _height;
        int cBytes = yBytes / 4;
        if (yuv420.Length < yBytes + 2 * cBytes)
            return false;

        uint inc = _header->WriteIdx + 1;
        _header->WriteIdx = inc;
        uint idx = inc % 3;

        ulong tsNs = (ulong)((double)Stopwatch.GetTimestamp() * 1_000_000_000.0 / Stopwatch.Frequency);
        *(ulong*)_tsPtrs[idx] = tsNs;

        // Convert planar YUV420p -> NV12 (Y plane followed by interleaved UV plane).
        byte* dst = (byte*)_framePtrs[idx];
        fixed (byte* srcPtr = yuv420)
        {
            Buffer.MemoryCopy(srcPtr, dst, yBytes, yBytes);
            byte* srcU = srcPtr + yBytes;
            byte* srcV = srcU + cBytes;
            byte* dstUV = dst + yBytes;
            for (int i = 0; i < cBytes; i++)
            {
                dstUV[i * 2] = srcU[i];
                dstUV[i * 2 + 1] = srcV[i];
            }
        }

        Thread.MemoryBarrier();
        _header->ReadIdx = inc;
        _header->State = SharedQueueStateReady;
        return true;
    }

    public unsafe void Close()
    {
        if (_header != null)
        {
            _header->State = SharedQueueStateStopping;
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
        Array.Clear(_tsPtrs);
        Array.Clear(_framePtrs);
        _width = 0;
        _height = 0;
        DevicePath = string.Empty;
    }

    public void Dispose() => Close();

    private static uint Align32(uint size) => (size + 31u) & ~31u;

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [LibraryImport("advapi32.dll", EntryPoint = "RegCloseKey")]
    private static partial int RegCloseKey(nint hKey);
}
