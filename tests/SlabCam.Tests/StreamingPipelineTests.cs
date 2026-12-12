using System.Buffers.Binary;
using SlabCam.Models;
using SlabCam.Streaming;
using Xunit;

namespace SlabCam.Tests;

public sealed class StreamingPipelineTests
{
    private static byte[] Header(ulong ptsAndFlags, uint word2)
    {
        byte[] h = new byte[ScrcpyPacketHeader.Size];
        BinaryPrimitives.WriteUInt64BigEndian(h, ptsAndFlags);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(8), word2);
        return h;
    }

    [Fact]
    public void PacketHeaderDecodesScrcpy5Flags()
    {
        var session = ScrcpyPacketHeader.Parse(Header((1UL << 63) | 1920u, 1080));
        Assert.True(session.IsSession);
        Assert.False(session.IsConfig);
        Assert.Equal(new FrameDimensions(1920, 1080), session.SessionDimensions);

        var config = ScrcpyPacketHeader.Parse(Header(1UL << 62, 42));
        Assert.True(config.IsConfig);
        Assert.Equal(0ul, config.PtsUs);
        Assert.Equal(42, config.PacketSize);

        var key = ScrcpyPacketHeader.Parse(Header((1UL << 61) | 123_456, 9000));
        Assert.True(key.IsKeyFrame);
        Assert.False(key.IsConfig);
        Assert.Equal(123_456ul, key.PtsUs);

        var delta = ScrcpyPacketHeader.Parse(Header(777, 10));
        Assert.False(delta.IsKeyFrame);
        Assert.Equal(777ul, delta.PtsUs);
    }

    [Fact]
    public void IvfFramerMergesConfigIntoNextPacketOnly()
    {
        var framer = new IvfFramer();
        // AV1 av1C record (0x81 ...) is stripped, leaving the sequence-header OBU.
        framer.SetPendingConfig([0x81, 0x04, 0x0C, 0x00, 0x0A, 0x0B]);

        new byte[] { 0xEE, 0xFF }.CopyTo(framer.BeginFrame(2));
        byte[] first = framer.CompleteFrame().ToArray();
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(first));
        Assert.Equal(0ul, BinaryPrimitives.ReadUInt64LittleEndian(first.AsSpan(4)));
        Assert.Equal(new byte[] { 0x0A, 0x0B, 0xEE, 0xFF }, first[12..]);

        new byte[] { 0x01 }.CopyTo(framer.BeginFrame(1));
        byte[] second = framer.CompleteFrame().ToArray();
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(second));
        Assert.Equal(1ul, BinaryPrimitives.ReadUInt64LittleEndian(second.AsSpan(4)));
        Assert.Equal(new byte[] { 0x01 }, second[12..]);
    }

    [Theory]
    [InlineData("h265", DecoderBackend.Cuda, "cuda", "hevc")]
    [InlineData("h264", DecoderBackend.Vaapi, "vaapi", "h264")]
    [InlineData("av1", DecoderBackend.Cuda, "cuda", "av1")]
    [InlineData("av1", DecoderBackend.Cpu, null, "libdav1d")]
    public void DecoderArgumentsFrameAsIvfAndNameTheDecoder(
        string codec,
        DecoderBackend backend,
        string? hwaccel,
        string decoderName
    )
    {
        List<string> args = FfmpegDecoder.BuildArguments(codec, backend);

        int input = args.IndexOf("pipe:0");
        Assert.Equal(["-f", "ivf", "-c:v", decoderName, "-i"], args[(input - 5)..input]);
        if (hwaccel is null)
        {
            Assert.DoesNotContain("-hwaccel", args);
            Assert.Contains("slice", args);
        }
        else
        {
            Assert.Equal(hwaccel, args[args.IndexOf("-hwaccel") + 1]);
        }
        Assert.Equal("pipe:1", args[^1]);
        Assert.Throws<ArgumentException>(() =>
            FfmpegDecoder.BuildArguments(codec, DecoderBackend.Auto)
        );
    }

    [Fact]
    public void AutoDecoderPrefersNvdecThenVaapiExceptForAv1()
    {
        if (!OperatingSystem.IsLinux())
            return;

        Assert.Equal(
            DecoderBackend.Cuda,
            FfmpegDecoder.Resolve(DecoderBackend.Auto, "av1", p => p == "/dev/nvidiactl")
        );
        Assert.Equal(
            DecoderBackend.Vaapi,
            FfmpegDecoder.Resolve(DecoderBackend.Auto, "h265", p => p == "/dev/dri/renderD128")
        );
        Assert.Equal(
            DecoderBackend.Cpu,
            FfmpegDecoder.Resolve(DecoderBackend.Auto, "av1", p => p == "/dev/dri/renderD128")
        );
        Assert.Equal(
            DecoderBackend.Vaapi,
            FfmpegDecoder.Resolve(DecoderBackend.Vaapi, "av1", _ => false)
        );
    }
}
