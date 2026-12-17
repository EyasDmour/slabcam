using System.Buffers.Binary;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Sinks;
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
    [InlineData("h265", DecoderBackend.D3D11va, "d3d11va", "hevc")]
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
        Assert.Equal("1", args[args.IndexOf("-filter_threads") + 1]);
        Assert.Equal(
            FfmpegDecoder.OutputsNv12(backend) ? "nv12" : "yuv420p",
            args[args.IndexOf("-pix_fmt") + 1]
        );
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

    [Fact]
    public void LatencyGuardIgnoresShortSpikesButDropsSustainedLagUntilAFreshKeyframe()
    {
        var guard = new LatencyGuard(frameIntervalMs: 16.7);
        const double captureMs = 1000.0;

        // Baseline: arrivals 20 ms after capture.
        Assert.Equal(
            PacketVerdict.Forward,
            guard.Evaluate(captureMs + 20, (ulong)(captureMs * 1000), false, 1)
        );

        // A short 400 ms spike passes (only 100 ms over budget).
        double t = 2000;
        Assert.Equal(PacketVerdict.Forward, guard.Evaluate(t + 420, (ulong)(t * 1000), false, 1));
        Assert.Equal(
            PacketVerdict.Forward,
            guard.Evaluate(t + 40, (ulong)(t * 1000 + 16_700), false, 1)
        );

        // Sustained 400 ms lag for over 300 ms triggers a catch-up.
        PacketVerdict v = PacketVerdict.Forward;
        for (int i = 0; i < 30 && v == PacketVerdict.Forward; i++)
        {
            double capture = 3000 + i * 16.7;
            v = guard.Evaluate(capture + 420, (ulong)(capture * 1000), false, 1);
        }
        Assert.Equal(PacketVerdict.DropAndRequestKeyFrame, v);
        Assert.True(guard.IsCatchingUp);

        // Stale packets (even a stale keyframe) are dropped; a fresh keyframe resumes.
        Assert.Equal(PacketVerdict.Drop, guard.Evaluate(3600, 3_180_000, false, 1));
        Assert.Equal(PacketVerdict.Drop, guard.Evaluate(3610, 3_190_000, true, 1));
        Assert.Equal(PacketVerdict.Forward, guard.Evaluate(3700, 3_680_000, true, 0));
        Assert.False(guard.IsCatchingUp);
    }

    [Fact]
    public void LatencyGuardCountsDecoderBacklogAndRetriesKeyframeRequests()
    {
        var guard = new LatencyGuard(frameIntervalMs: 20, keyFrameRetryMs: 2000);
        // No transport lag, but 60 frames stuck in the decoder (1.2 s) exceeds the hard limit.
        Assert.Equal(PacketVerdict.DropAndRequestKeyFrame, guard.Evaluate(0, 0, false, 60));
        Assert.Equal(PacketVerdict.Drop, guard.Evaluate(1000, 0, false, 0));
        Assert.Equal(PacketVerdict.DropAndRequestKeyFrame, guard.Evaluate(2100, 0, false, 0));
        Assert.Equal(PacketVerdict.Forward, guard.Evaluate(2200, 0, true, 0));
    }

    [Fact]
    public void LatencyGuardRespectsCooldownBetweenResets()
    {
        var guard = new LatencyGuard(frameIntervalMs: 20, keyFrameRetryMs: 2000);
        // Triggers catch-up at t = 500, then resumes on a fresh keyframe at t = 600.
        Assert.Equal(PacketVerdict.DropAndRequestKeyFrame, guard.Evaluate(500, 0, false, 60));
        Assert.Equal(PacketVerdict.Forward, guard.Evaluate(600, 580_000, true, 0));
        Assert.False(guard.IsCatchingUp);

        // Sustained lag immediately after resume waits until keyFrameRetryMs has elapsed.
        Assert.Equal(PacketVerdict.Forward, guard.Evaluate(1200, 580_000, false, 60));
        Assert.False(guard.IsCatchingUp);

        // Once keyFrameRetryMs has elapsed from t = 500, a new catch-up cycle is allowed.
        Assert.Equal(
            PacketVerdict.DropAndRequestKeyFrame,
            guard.Evaluate(2550, 580_000, false, 60)
        );
        Assert.True(guard.IsCatchingUp);
    }

    [Fact]
    public void OtherOpenersAreFoundThroughProcFdLinks()
    {
        if (!OperatingSystem.IsLinux())
            return;

        string root = Path.Combine(Path.GetTempPath(), $"slabcam-proc-{Guid.NewGuid():N}");
        try
        {
            string otherFd = Path.Combine(root, "4242", "fd");
            string selfFd = Path.Combine(root, Environment.ProcessId.ToString(), "fd");
            Directory.CreateDirectory(otherFd);
            Directory.CreateDirectory(selfFd);
            Directory.CreateDirectory(Path.Combine(root, "sys"));
            File.CreateSymbolicLink(Path.Combine(selfFd, "3"), "/dev/video10");
            File.CreateSymbolicLink(Path.Combine(otherFd, "7"), "/dev/null");

            Assert.False(V4l2VideoSink.HasOtherOpeners("/dev/video10", root));

            File.CreateSymbolicLink(Path.Combine(otherFd, "9"), "/dev/video10");
            Assert.True(V4l2VideoSink.HasOtherOpeners("/dev/video10", root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentStopAsyncCallsDoNotThrow()
    {
        var session = new StreamSession(new EffectPipeline([]), new DummySink());
        var config = new StreamConfig(
            Serial: "fake-serial",
            ScrcpyVersion: "5.0.1",
            ServerJarPath: "/nonexistent/scrcpy-server.jar",
            VirtualDevice: "/dev/null",
            CameraId: "0",
            CameraFacing: "back",
            AspectRatio: "16:9",
            ResolutionPreset: "1080p",
            TargetFps: 30,
            BitrateBps: 8_000_000,
            CaptureOrientation: "",
            InitialZoom: 1.0,
            ZoomMin: 0.6,
            ZoomMax: 30.0,
            InitialTorch: false
        );

        for (int i = 0; i < 20; i++)
        {
            session.Start(config);
            await Task.WhenAll(
                session.StopAsync(keepOutputOpen: true),
                session.StopAsync(keepOutputOpen: true),
                session.StopAsync(keepOutputOpen: false)
            );
            Assert.False(session.IsRunning);
        }

        await session.DisposeAsync();
    }

    private sealed class DummySink : IVideoSink
    {
        public bool IsOpen { get; private set; }
        public string DevicePath { get; private set; } = string.Empty;

        public SinkOpenResult Open(string devicePath, int width, int height, double fps)
        {
            IsOpen = true;
            DevicePath = devicePath;
            return new SinkOpened();
        }

        public bool WriteFrame(ReadOnlySpan<byte> yuv420) => true;

        public void Close() => IsOpen = false;

        public void Dispose() => Close();
    }
}
