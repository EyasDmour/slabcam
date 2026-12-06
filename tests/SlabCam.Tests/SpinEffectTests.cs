using SlabCam.Effects;
using SlabCam.Models;
using Xunit;

namespace SlabCam.Tests;

public sealed class SpinEffectTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => 10_000_000;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan delta) =>
            _ticks += (long)(delta.TotalSeconds * TimestampFrequency);
    }

    [Fact]
    public void ScaleAndAngleCurvesMatchEndpointsAndMidpoint()
    {
        Assert.Equal(1.0, SpinMath.ScaleAt(0.0), 5);
        Assert.Equal(0.5, SpinMath.ScaleAt(0.5), 5);
        Assert.Equal(1.0, SpinMath.ScaleAt(1.0), 5);

        Assert.Equal(0.0, SpinMath.AngleAt(0.0), 5);
        Assert.Equal(Math.PI, SpinMath.AngleAt(0.5), 5);
        Assert.Equal(2.0 * Math.PI, SpinMath.AngleAt(1.0), 5);
    }

    [Fact]
    public void RenderSpinZoomsOutWithBlackSurroundMirrorsBackfaceAndHandlesEdgeOn()
    {
        var dims = new FrameDimensions(32, 16);
        int yBytes = dims.YPlaneLength;
        int cBytes = dims.ChromaPlaneLength;
        byte[] src = new byte[dims.Yuv420Length];
        for (int y = 0; y < dims.Height; y++)
        {
            for (int x = 0; x < dims.Width; x++)
                src[y * dims.Width + x] = x < dims.Width / 2 ? (byte)80 : (byte)200;
        }
        src.AsSpan(yBytes, cBytes).Fill(90);
        src.AsSpan(yBytes + cBytes, cBytes).Fill(170);

        byte[] dst = new byte[src.Length];

        SpinMath.RenderSpinYuv420(src, dst, dims, 0.0, 0, 1, 0);
        Assert.Equal(src, dst);

        SpinMath.RenderSpinYuv420(src, dst, dims, 1.0, 0, 1, 0);
        Assert.Equal(src, dst);

        // At t=0.5 around Y axis: half scale + 180 deg flip -> black outer corners and swapped sides.
        SpinMath.RenderSpinYuv420(src, dst, dims, 0.5, 0, 1, 0);
        Assert.Equal(16, dst[0]);
        Assert.Equal(16, dst[dims.Width - 1]);
        Assert.Equal(16, dst[(dims.Height - 1) * dims.Width]);
        Assert.Equal(16, dst[yBytes - 1]);
        Assert.Equal(128, dst[yBytes]);
        Assert.Equal(128, dst[yBytes + cBytes]);

        byte leftInteriorY = dst[8 * dims.Width + 12];
        byte rightInteriorY = dst[8 * dims.Width + 19];
        Assert.InRange(leftInteriorY, 141, 235);
        Assert.InRange(rightInteriorY, 41, 99);
        Assert.True(leftInteriorY > rightInteriorY);

        // Exact edge-on viewing angle (turns=0.5 at t=0.5 -> 90 deg) renders black without crashing.
        SpinMath.RenderSpinYuv420(
            src,
            dst,
            dims,
            0.5,
            0,
            1,
            0,
            new SpinOptions(TimeSpan.FromSeconds(1), Turns: 0.5)
        );
        Assert.Equal(16, dst[0]);
        Assert.Equal(16, dst[8 * dims.Width + 16]);
    }

    [Fact]
    public void SpinEffectAndPipelineLifecycle()
    {
        var clock = new ManualTimeProvider();
        var spin = new SpinThatShitEffect(
            new SpinOptions(TimeSpan.FromMilliseconds(1000)),
            clock,
            new Random(42)
        );
        var pipeline = new EffectPipeline([spin]);

        bool? lastState = null;
        pipeline.ActiveStateChanged += s => lastState = s;

        var dims = new FrameDimensions(16, 8);
        byte[] src = new byte[dims.Yuv420Length];
        Array.Fill(src, (byte)150);

        ReadOnlySpan<byte> idle = pipeline.ProcessFrame(
            src,
            dims,
            FrameTransform.Identity,
            TimeSpan.Zero,
            out bool appliedIdle
        );
        Assert.False(appliedIdle);
        Assert.Equal(src.Length, idle.Length);

        spin.Trigger();
        Assert.True(spin.IsActive);
        Assert.True(lastState);

        clock.Advance(TimeSpan.FromMilliseconds(450));
        ReadOnlySpan<byte> spun = pipeline.ProcessFrame(
            src,
            dims,
            FrameTransform.Identity,
            TimeSpan.FromMilliseconds(450),
            out bool appliedSpin
        );
        Assert.True(appliedSpin);
        Assert.Equal(16, spun[0]); // Black border around half-size card.

        clock.Advance(TimeSpan.FromMilliseconds(600));
        _ = pipeline.ProcessFrame(
            src,
            dims,
            FrameTransform.Identity,
            TimeSpan.FromMilliseconds(1050),
            out bool appliedEnd
        );
        Assert.False(appliedEnd);
        Assert.False(spin.IsActive);
        Assert.False(lastState);
    }
}
