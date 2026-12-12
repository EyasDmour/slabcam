using System.Buffers.Binary;
using SlabCam.Models;

namespace SlabCam.Streaming;

/// <summary>Control message types understood by scrcpy-server 5.x.</summary>
internal static class ScrcpyControl
{
    public const byte ResetVideo = 17;
    public const byte CameraSetTorch = 18;
    public const byte CameraZoomIn = 19;
    public const byte CameraZoomOut = 20;
}

/// <summary>
/// The 12-byte header scrcpy-server 5.x puts before every video packet (send_frame_meta=true).
/// Bytes 0-7 hold the PTS in microseconds plus three flag bits; for session packets bytes 4-11
/// hold the new width and height instead, otherwise bytes 8-11 hold the payload size.
/// </summary>
internal readonly record struct ScrcpyPacketHeader(ulong PtsAndFlags, uint Word2)
{
    public const int Size = 12;

    private const ulong SessionFlag = 1UL << 63;
    private const ulong ConfigFlag = 1UL << 62;
    private const ulong KeyFrameFlag = 1UL << 61;
    private const ulong PtsMask = KeyFrameFlag - 1;

    public bool IsSession => (PtsAndFlags & SessionFlag) != 0;
    public bool IsConfig => !IsSession && (PtsAndFlags & ConfigFlag) != 0;
    public bool IsKeyFrame => !IsSession && (PtsAndFlags & KeyFrameFlag) != 0;

    /// <summary>Capture timestamp of a media packet, in microseconds of the phone's clock.</summary>
    public ulong PtsUs => IsSession || IsConfig ? 0 : PtsAndFlags & PtsMask;

    public int PacketSize => (int)Word2;

    public FrameDimensions SessionDimensions => new((int)(uint)PtsAndFlags, (int)Word2);

    public static ScrcpyPacketHeader Parse(ReadOnlySpan<byte> header) =>
        new(
            BinaryPrimitives.ReadUInt64BigEndian(header),
            BinaryPrimitives.ReadUInt32BigEndian(header[8..])
        );
}
