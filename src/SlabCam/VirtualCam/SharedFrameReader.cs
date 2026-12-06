using System.IO.MemoryMappedFiles;

namespace SlabCam.VirtualCam;

internal enum FrameReadStatus
{
    Ok = 0,
    FileMissing,
    OpenFailed,
    FileTooSmall,
    MapFailed,
    BadMagic,
    BadVersion,
    StateNotReady,
    HeartbeatStale,
    SeqZero,
    InvalidDimensions,
    FrameTooLarge,
}

internal readonly record struct FrameReadResult(
    FrameReadStatus Status,
    int SrcWidth = 0,
    int SrcHeight = 0,
    long FrameSeq = 0,
    uint HeaderState = 0,
    double HeartbeatAgeMs = 0,
    int CopyRetries = 0,
    string? Detail = null
)
{
    public bool IsOk => Status == FrameReadStatus.Ok;
}

/// <summary>
/// Read-only consumer of SlabCam's file-backed shared ring buffer
/// (<c>C:\ProgramData\SlabCam\frame.shm</c>). Reports exact diagnostic reasons
/// whenever a frame cannot be read so standby transitions are 100% transparent.
/// </summary>
internal sealed unsafe class SharedFrameReader : IDisposable
{
    private readonly string _path;
    private FileStream? _stream;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private byte* _basePtr;
    private long _lastOpenAttemptUtcTicks;
    private FrameReadStatus _lastOpenStatus = FrameReadStatus.FileMissing;
    private string? _lastOpenDetail;

    public SharedFrameReader(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? VirtualCamProtocol.SharedFramePath : path;
    }

    public FrameReadResult TryBlitLatestFrame(
        byte* dst,
        int dstPitch,
        int dstWidth,
        int dstHeight,
        bool isNv12
    )
    {
        if (!EnsureMapped())
            return new FrameReadResult(_lastOpenStatus, Detail: _lastOpenDetail);

        VirtualCamSharedHeader* header = (VirtualCamSharedHeader*)_basePtr;

        // Lock-free 3-slot seqlock read: snapshot FrameSeq before blitting and verify after
        // Copying that the writer hasn't wrapped the 3-slot ring mid-copy (retry up to 2x).
        for (int attempt = 0; attempt < 2; attempt++)
        {
            uint magic = Volatile.Read(ref header->Magic);
            if (magic != VirtualCamProtocol.Magic)
                return new FrameReadResult(FrameReadStatus.BadMagic, Detail: $"magic=0x{magic:X8}");

            uint version = Volatile.Read(ref header->Version);
            if (version != VirtualCamProtocol.ProtocolVersion)
                return new FrameReadResult(
                    FrameReadStatus.BadVersion,
                    Detail: $"version={version}"
                );

            uint state = Volatile.Read(ref header->State);
            if (state != VirtualCamProtocol.StateReady)
                return new FrameReadResult(FrameReadStatus.StateNotReady, HeaderState: state);

            long heartbeat = Volatile.Read(ref header->HeartbeatUtcTicks);
            long ageTicks = DateTime.UtcNow.Ticks - heartbeat;
            double ageMs = ageTicks / (double)TimeSpan.TicksPerMillisecond;
            if (
                ageTicks > VirtualCamProtocol.StaleHeartbeatTicks
                || ageTicks < -TimeSpan.TicksPerMinute
            )
                return new FrameReadResult(
                    FrameReadStatus.HeartbeatStale,
                    HeaderState: state,
                    HeartbeatAgeMs: ageMs
                );

            long seqBefore = Volatile.Read(ref header->FrameSeq);
            if (seqBefore <= 0)
                return new FrameReadResult(
                    FrameReadStatus.SeqZero,
                    HeaderState: state,
                    HeartbeatAgeMs: ageMs
                );

            int srcW = (int)Volatile.Read(ref header->Width);
            int srcH = (int)Volatile.Read(ref header->Height);
            if (
                srcW <= 1
                || srcH <= 1
                || (srcW & 1) != 0
                || (srcH & 1) != 0
                || srcW > VirtualCamProtocol.MaxFrameWidth
                || srcH > VirtualCamProtocol.MaxFrameHeight
            )
            {
                return new FrameReadResult(
                    FrameReadStatus.InvalidDimensions,
                    SrcWidth: srcW,
                    SrcHeight: srcH,
                    FrameSeq: seqBefore,
                    HeaderState: state,
                    HeartbeatAgeMs: ageMs
                );
            }

            int nv12Size = VirtualCamProtocol.Nv12ByteSize(srcW, srcH);
            if (nv12Size <= 0 || nv12Size > VirtualCamProtocol.SlotStrideBytes)
            {
                return new FrameReadResult(
                    FrameReadStatus.FrameTooLarge,
                    SrcWidth: srcW,
                    SrcHeight: srcH,
                    FrameSeq: seqBefore,
                    HeaderState: state,
                    HeartbeatAgeMs: ageMs,
                    Detail: $"nv12Bytes={nv12Size}"
                );
            }

            int slot = (int)(seqBefore % VirtualCamProtocol.SlotCount);
            byte* srcPtr = _basePtr + VirtualCamProtocol.GetSlotOffset(slot);

            if (isNv12)
                VirtualCamFrameBlitter.BlitNv12ToNv12(
                    srcPtr,
                    srcW,
                    srcH,
                    dst,
                    dstPitch,
                    dstWidth,
                    dstHeight
                );
            else
                VirtualCamFrameBlitter.BlitNv12ToRgb32(
                    srcPtr,
                    srcW,
                    srcH,
                    dst,
                    dstPitch,
                    dstWidth,
                    dstHeight
                );

            Thread.MemoryBarrier();
            long seqAfter = Volatile.Read(ref header->FrameSeq);
            if (seqAfter == seqBefore || seqAfter - seqBefore < VirtualCamProtocol.SlotCount)
            {
                return new FrameReadResult(
                    FrameReadStatus.Ok,
                    SrcWidth: srcW,
                    SrcHeight: srcH,
                    FrameSeq: seqBefore,
                    HeaderState: state,
                    HeartbeatAgeMs: ageMs,
                    CopyRetries: attempt
                );
            }

            DiagLog.Warn(
                "SharedFrameReader",
                $"Slot overwritten mid-copy attempt={attempt + 1} seqBefore={seqBefore} seqAfter={seqAfter}"
            );
        }

        return new FrameReadResult(
            FrameReadStatus.Ok,
            CopyRetries: 2,
            Detail: "returned after 2 copy attempts"
        );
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
            {
                SetOpenFailure(FrameReadStatus.FileMissing, $"path={_path}");
                return false;
            }

            var stream = new FileStream(
                _path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );

            if (stream.Length < VirtualCamProtocol.TotalMappingBytes)
            {
                long len = stream.Length;
                stream.Dispose();
                SetOpenFailure(
                    FrameReadStatus.FileTooSmall,
                    $"len={len} expected>={VirtualCamProtocol.TotalMappingBytes}"
                );
                return false;
            }

            var mmf = MemoryMappedFile.CreateFromFile(
                stream,
                mapName: null,
                capacity: VirtualCamProtocol.TotalMappingBytes,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: false
            );

            var accessor = mmf.CreateViewAccessor(
                0,
                VirtualCamProtocol.TotalMappingBytes,
                MemoryMappedFileAccess.Read
            );
            byte* ptr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            if (ptr == null)
            {
                accessor.Dispose();
                mmf.Dispose();
                SetOpenFailure(FrameReadStatus.MapFailed, "AcquirePointer returned null");
                return false;
            }

            _stream = stream;
            _mmf = mmf;
            _accessor = accessor;
            _basePtr = ptr;
            _lastOpenStatus = FrameReadStatus.Ok;
            _lastOpenDetail = null;
            DiagLog.Info(
                "SharedFrameReader",
                $"Mapped shared frame buffer: {_path} ({VirtualCamProtocol.TotalMappingBytes} bytes)"
            );
            return true;
        }
        catch (Exception ex)
        {
            CloseMapping();
            SetOpenFailure(FrameReadStatus.OpenFailed, $"{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void SetOpenFailure(FrameReadStatus status, string detail)
    {
        if (_lastOpenStatus != status || _lastOpenDetail != detail)
        {
            DiagLog.Warn("SharedFrameReader", $"EnsureMapped failed status={status} {detail}");
            _lastOpenStatus = status;
            _lastOpenDetail = detail;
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

    public void Dispose()
    {
        DiagLog.Info("SharedFrameReader", "Dispose()");
        CloseMapping();
    }
}
