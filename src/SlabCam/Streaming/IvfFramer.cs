using System.Buffers.Binary;
using System.Text;

namespace SlabCam.Streaming;

/// <summary>
/// Wraps scrcpy video packets in IVF frames for ffmpeg's stdin, merging each codec-config packet
/// (SPS/PPS/VPS or the AV1 sequence header) into the media packet that follows it, the same way
/// scrcpy's own client does, so every IVF frame is independently decodable.
/// </summary>
internal sealed class IvfFramer
{
    public const int FileHeaderSize = 32;
    public const int FrameHeaderSize = 12;

    private byte[] _buffer = new byte[1024 * 1024];
    private byte[] _pendingConfig = [];
    private int _pendingConfigLength;
    private int _packetLength;
    private ulong _frameIndex;

    /// <summary>Remembers a config packet so it is prepended to the next media packet.</summary>
    public void SetPendingConfig(ReadOnlySpan<byte> configPacket)
    {
        ReadOnlySpan<byte> payload = configPacket[GetAv1ConfigHeaderStripLength(configPacket)..];
        if (_pendingConfig.Length < payload.Length)
            _pendingConfig = new byte[payload.Length];
        payload.CopyTo(_pendingConfig);
        _pendingConfigLength = payload.Length;
    }

    /// <summary>Returns the slot the next media packet's payload must be read into.</summary>
    public Memory<byte> BeginFrame(int packetLength)
    {
        int needed = FrameHeaderSize + _pendingConfigLength + packetLength;
        if (_buffer.Length < needed)
            _buffer = new byte[Math.Max(needed, _buffer.Length * 2)];

        _packetLength = packetLength;
        return _buffer.AsMemory(FrameHeaderSize + _pendingConfigLength, packetLength);
    }

    /// <summary>Finishes the frame started by <see cref="BeginFrame"/>: header, config, packet.</summary>
    public ReadOnlyMemory<byte> CompleteFrame()
    {
        int payloadLength = _pendingConfigLength + _packetLength;
        _pendingConfig.AsSpan(0, _pendingConfigLength).CopyTo(_buffer.AsSpan(FrameHeaderSize));
        WriteFrameHeader(_buffer, payloadLength, _frameIndex++);
        _pendingConfigLength = 0;
        return _buffer.AsMemory(0, FrameHeaderSize + payloadLength);
    }

    public static byte[] CreateFileHeader(string fourCc, int width, int height, int fps)
    {
        byte[] dst = new byte[FileHeaderSize];
        "DKIF"u8.CopyTo(dst);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.AsSpan(4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.AsSpan(6), FileHeaderSize);
        Encoding.ASCII.GetBytes(fourCc.AsSpan(0, 4), dst.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(
            dst.AsSpan(12),
            (ushort)Math.Clamp(width, 1, ushort.MaxValue)
        );
        BinaryPrimitives.WriteUInt16LittleEndian(
            dst.AsSpan(14),
            (ushort)Math.Clamp(height, 1, ushort.MaxValue)
        );
        BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(16), (uint)Math.Max(1, fps));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(20), 1u);
        return dst;
    }

    internal static void WriteFrameHeader(Span<byte> dst, int frameSize, ulong pts)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst, (uint)frameSize);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[4..], pts);
    }

    /// <summary>
    /// Android's AV1 encoder emits its config as an av1C record (marker byte 0x81 + 3 bytes) in
    /// front of the sequence-header OBU; ffmpeg wants bare OBUs inside IVF. A real OBU can never
    /// start with 0x81 because that would set the forbidden bit.
    /// </summary>
    internal static int GetAv1ConfigHeaderStripLength(ReadOnlySpan<byte> packet) =>
        packet.Length >= 4 && packet[0] == 0x81 ? 4 : 0;
}
