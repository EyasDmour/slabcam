using System.Runtime.InteropServices;

namespace SlabCam.Sinks;

/// <summary>
/// Shared binary contract between the SlabCam desktop app (producer) and
/// <c>SlabCam.VirtualCam.dll</c> (Windows 11 Media Foundation Frame Server COM media source).
/// Linked into both projects so CLSID, shared file path, and header layout can never drift.
/// </summary>
public static class VirtualCamProtocol
{
    public const string Clsid = "6A3F1C8E-4B92-4D7E-A815-9C2E7F4B1D30";
    public static readonly Guid ClsidGuid = new(Clsid);

    public const string FriendlyName = "SlabCam";
    public const string DllFileName = "SlabCam.VirtualCam.dll";
    public const string SharedFileName = "frame.shm";

    public const uint Magic = 0x42414C53u; // "SLAB" (little-endian)
    public const uint ProtocolVersion = 2u;

    public const uint StateStopped = 0u;
    public const uint StateStarting = 1u;
    public const uint StateReady = 2u;

    public const int HeaderSizeBytes = 4096;
    public const int SlotCount = 3;

    // 25 MiB per slot accommodates up to 4096x4096 NV12 (25,165,824 bytes = 24 MiB) with margin,
    // including portrait 4K (1512x2688 / 2160x3840) and Max sensor frames (e.g. 3000x4000).
    public const int SlotStrideBytes = 25 * 1024 * 1024;
    public const long TotalMappingBytes = HeaderSizeBytes + (long)SlotCount * SlotStrideBytes;

    public const int MaxFrameWidth = 4096;
    public const int MaxFrameHeight = 4096;

    // Treat producer frames older than 2 seconds as stale (e.g. abrupt exit) and output standby.
    public const long StaleHeartbeatTicks = TimeSpan.TicksPerSecond * 2;

    public static string ProgramDataDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SlabCam"
        );

    public static string LogsDir => Path.Combine(ProgramDataDir, "logs");

    public static string SharedFramePath => Path.Combine(ProgramDataDir, SharedFileName);

    public static string InstalledDllDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            "SlabCam"
        );

    public static string InstalledDllPath => Path.Combine(InstalledDllDir, DllFileName);

    public static long GetSlotOffset(int slotIndex) =>
        HeaderSizeBytes + (long)slotIndex * SlotStrideBytes;

    public static int Nv12ByteSize(int width, int height) => width * height * 3 / 2;

    /// <summary>
    /// Converts planar YUV420p (I420: Y, U, V) into tight NV12 (Y followed by interleaved UV).
    /// </summary>
    public static unsafe bool ConvertYuv420pToNv12(
        ReadOnlySpan<byte> yuv420,
        byte* dstNv12,
        int width,
        int height
    )
    {
        if (dstNv12 == null || width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
            return false;

        int yBytes = width * height;
        int cBytes = yBytes / 4;
        int nv12Bytes = yBytes + 2 * cBytes;
        if (yuv420.Length < nv12Bytes || nv12Bytes > SlotStrideBytes)
            return false;

        fixed (byte* srcPtr = yuv420)
        {
            Buffer.MemoryCopy(srcPtr, dstNv12, SlotStrideBytes, yBytes);
            byte* srcU = srcPtr + yBytes;
            byte* srcV = srcU + cBytes;
            byte* dstUV = dstNv12 + yBytes;
            byte* endU = srcU + cBytes;

            while (srcU < endU)
            {
                *dstUV++ = *srcU++;
                *dstUV++ = *srcV++;
            }
        }

        return true;
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct VirtualCamSharedHeader
{
    public uint Magic;
    public uint Version;
    public uint State;
    public uint Width;
    public uint Height;
    public uint FpsNum;
    public uint FpsDen;
    public uint SlotCount;
    public uint SlotStrideBytes;
    public uint Reserved0;
    public long FrameSeq;
    public long HeartbeatUtcTicks;
}
