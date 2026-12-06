using System.IO.MemoryMappedFiles;

namespace SlabCam.VirtualCam;

/// <summary>
/// Read-only consumer of SlabCam's file-backed shared ring buffer
/// (<c>C:\ProgramData\SlabCam\frame.shm</c>). Safely handles missing files,
/// producer restarts, and resolution changes without ever holding a write lock.
/// </summary>
internal sealed unsafe class SharedFrameReader : IDisposable
{
    private readonly string _path;
    private FileStream? _stream;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private byte* _basePtr;
    private long _lastOpenAttemptUtcTicks;

    public SharedFrameReader(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? VirtualCamProtocol.SharedFramePath : path;
    }

    public bool TryBlitLatestFrame(byte* dst, int dstPitch, int dstWidth, int dstHeight, bool isNv12)
    {
        if (!EnsureMapped())
            return false;

        VirtualCamSharedHeader* header = (VirtualCamSharedHeader*)_basePtr;

        // Retry once if the producer advances the frame sequence mid-copy.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (Volatile.Read(ref header->Magic) != VirtualCamProtocol.Magic ||
                Volatile.Read(ref header->Version) != VirtualCamProtocol.ProtocolVersion ||
                Volatile.Read(ref header->State) != VirtualCamProtocol.StateReady)
            {
                return false;
            }

            long heartbeat = Volatile.Read(ref header->HeartbeatUtcTicks);
            long ageTicks = DateTime.UtcNow.Ticks - heartbeat;
            if (ageTicks > VirtualCamProtocol.StaleHeartbeatTicks || ageTicks < -TimeSpan.TicksPerMinute)
                return false;

            long seqBefore = Volatile.Read(ref header->FrameSeq);
            if (seqBefore <= 0)
                return false;

            int srcW = (int)Volatile.Read(ref header->Width);
            int srcH = (int)Volatile.Read(ref header->Height);
            if (srcW <= 1 || srcH <= 1 ||
                (srcW & 1) != 0 || (srcH & 1) != 0 ||
                srcW > VirtualCamProtocol.MaxFrameWidth ||
                srcH > VirtualCamProtocol.MaxFrameHeight)
            {
                return false;
            }

            int nv12Size = VirtualCamProtocol.Nv12ByteSize(srcW, srcH);
            if (nv12Size <= 0 || nv12Size > VirtualCamProtocol.SlotStrideBytes)
                return false;

            int slot = (int)(seqBefore % VirtualCamProtocol.SlotCount);
            byte* srcPtr = _basePtr + VirtualCamProtocol.GetSlotOffset(slot);

            if (isNv12)
                VirtualCamFrameBlitter.BlitNv12ToNv12(srcPtr, srcW, srcH, dst, dstPitch, dstWidth, dstHeight);
            else
                VirtualCamFrameBlitter.BlitNv12ToRgb32(srcPtr, srcW, srcH, dst, dstPitch, dstWidth, dstHeight);

            Thread.MemoryBarrier();
            long seqAfter = Volatile.Read(ref header->FrameSeq);
            if (seqAfter == seqBefore || seqAfter - seqBefore < VirtualCamProtocol.SlotCount)
                return true;
        }

        return true;
    }

    private bool EnsureMapped()
    {
        if (_basePtr != null)
            return true;

        long now = DateTime.UtcNow.Ticks;
        if (now - _lastOpenAttemptUtcTicks < TimeSpan.TicksPerMillisecond * 250)
            return false;

        _lastOpenAttemptUtcTicks = now;

        try
        {
            if (!File.Exists(_path))
                return false;

            var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length < VirtualCamProtocol.TotalMappingBytes)
            {
                stream.Dispose();
                return false;
            }

            var mmf = MemoryMappedFile.CreateFromFile(
                stream,
                mapName: null,
                capacity: VirtualCamProtocol.TotalMappingBytes,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: false);

            var accessor = mmf.CreateViewAccessor(0, VirtualCamProtocol.TotalMappingBytes, MemoryMappedFileAccess.Read);
            byte* ptr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            if (ptr == null)
            {
                accessor.Dispose();
                mmf.Dispose();
                return false;
            }

            _stream = stream;
            _mmf = mmf;
            _accessor = accessor;
            _basePtr = ptr;
            return true;
        }
        catch
        {
            CloseMapping();
            return false;
        }
    }

    private void CloseMapping()
    {
        if (_basePtr != null && _accessor is not null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _basePtr = null;
        }

        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
        _stream?.Dispose();
        _stream = null;
    }

    public void Dispose() => CloseMapping();
}
