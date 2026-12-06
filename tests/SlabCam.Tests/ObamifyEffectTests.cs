using SlabCam.Effects;
using SlabCam.Models;
using Xunit;

namespace SlabCam.Tests;

public sealed class ObamifyEffectTests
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
    public void EmbeddedAssetsLoadAndResampleCleanly()
    {
        foreach (int n in new[] { 256, 128, 96 })
        {
            ObamifyTarget target = ObamifyAssets.GetTarget(n);
            Assert.Equal(n, target.Size);
            Assert.Equal(n * n * 3, target.Rgb.Length);
            Assert.Equal(n * n, target.Weights.Length);
            Assert.Contains(target.Weights, w => w > 200);

            byte first = target.Rgb[0];
            Assert.Contains(target.Rgb, b => b != first);
        }
    }

    [Theory]
    [InlineData(48, 3L)]
    [InlineData(128, 13L)]
    public void GeneticSolverProducesValidBijectionAndImprovesHeuristic(int n, long proximity)
    {
        ObamifyTarget target = ObamifyAssets.GetTarget(n);
        byte[] sourceRgb = new byte[n * n * 3];
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int idx = (y * n + x) * 3;
                sourceRgb[idx] = (byte)(x * 255 / (n - 1));
                sourceRgb[idx + 1] = (byte)(y * 255 / (n - 1));
                sourceRgb[idx + 2] = (byte)(((x ^ y) * 11) & 0xFF);
            }
        }

        ObamifyOptions opts = ObamifyOptions.Default with
        {
            GridSize = n,
            ProximityImportance = proximity,
            SwapsPerPixelPerGen = n >= 128 ? 64 : 96,
        };
        long initialCost = 0;
        for (int i = 0; i < n * n; i++)
        {
            int x = i % n;
            int y = i / n;
            int c = i * 3;
            initialCost += ObamifySolver.Heuristic(
                x,
                y,
                x,
                y,
                sourceRgb[c],
                sourceRgb[c + 1],
                sourceRgb[c + 2],
                target.Rgb[c],
                target.Rgb[c + 1],
                target.Rgb[c + 2],
                target.Weights[i],
                opts.ProximityImportance
            );
        }

        int[] assignments = ObamifySolver.SolveGenetic(sourceRgb, target, opts);
        Assert.Equal(n * n, assignments.Length);

        bool[] seen = new bool[n * n];
        long solvedCost = 0;
        for (int dstIdx = 0; dstIdx < assignments.Length; dstIdx++)
        {
            int srcIdx = assignments[dstIdx];
            Assert.InRange(srcIdx, 0, n * n - 1);
            Assert.False(seen[srcIdx], $"Duplicate assignment for source cell {srcIdx}");
            seen[srcIdx] = true;

            int sx = srcIdx % n;
            int sy = srcIdx / n;
            int dx = dstIdx % n;
            int dy = dstIdx / n;
            int sc = srcIdx * 3;
            int dc = dstIdx * 3;
            solvedCost += ObamifySolver.Heuristic(
                sx,
                sy,
                dx,
                dy,
                sourceRgb[sc],
                sourceRgb[sc + 1],
                sourceRgb[sc + 2],
                target.Rgb[dc],
                target.Rgb[dc + 1],
                target.Rgb[dc + 2],
                target.Weights[dstIdx],
                opts.ProximityImportance
            );
        }

        Assert.True(
            solvedCost < initialCost * 0.90,
            $"Expected solved heuristic {solvedCost} < 90% of initial {initialCost}"
        );
    }

    [Theory]
    [InlineData(640, 360, 48)]
    [InlineData(360, 640, 48)]
    [InlineData(640, 360, 256)]
    public void MorphSimConvergesWithoutNaNAndRendersValidYuv420(
        int width,
        int height,
        int gridSize
    )
    {
        var dims = new FrameDimensions(width, height);
        byte[] srcFrame = MakeColorfulYuvFrame(dims);

        ObamifySolver.SampleYuv420Grid(
            srcFrame,
            dims,
            gridSize,
            out byte[] srcRgb,
            out byte[] srcYuv
        );
        ObamifyTarget target = ObamifyAssets.GetTarget(gridSize);
        ObamifyOptions opts = ObamifyOptions.Default with
        {
            GridSize = gridSize,
            ProximityImportance = ObamifyOptions.ScaleProximityForGrid(gridSize),
            SwapsPerPixelPerGen = gridSize >= 256 ? 48 : 96,
        };
        int[] assignments = ObamifySolver.SolveGenetic(srcRgb, target, opts);

        var sim = new ObamifyMorphSim(dims, gridSize, srcYuv, assignments, opts);
        for (int s = 0; s < opts.SettleAge + 5; s++)
            sim.Step();

        Assert.True(sim.IsSettled);
        Assert.False(sim.HasAnyNonFiniteState());

        byte[] output = new byte[dims.Yuv420Length];
        sim.RenderYuv420(output);

        // Center pixel of settled Obama portrait should not be pure black (Y == 16).
        int centerY = output[(height / 2) * width + (width / 2)];
        Assert.NotEqual(16, centerY);

        // Outer pillarbox/letterbox corner outside the centered 1:1 square should be black (Y == 16).
        Assert.Equal(16, output[0]);
    }

    [Fact]
    public void MorphSimAnimationCurveDoesNotAccelerateAtFinish()
    {
        const int n = 48;
        var dims = new FrameDimensions(320, 180);
        byte[] srcFrame = MakeColorfulYuvFrame(dims);

        ObamifySolver.SampleYuv420Grid(srcFrame, dims, n, out byte[] srcRgb, out byte[] srcYuv);
        ObamifyTarget target = ObamifyAssets.GetTarget(n);
        ObamifyOptions opts = ObamifyOptions.Default with
        {
            GridSize = n,
            ProximityImportance = ObamifyOptions.ScaleProximityForGrid(n),
            SwapsPerPixelPerGen = 48,
        };
        int[] assignments = ObamifySolver.SolveGenetic(srcRgb, target, opts);
        var sim = new ObamifyMorphSim(dims, n, srcYuv, assignments, opts);

        float speedMid = 0.0f;
        float speedLate = 0.0f;
        for (int s = 1; s <= opts.SettleAge - 15; s++)
        {
            sim.Step();
            if (s == 90)
                speedMid = sim.ComputeMeanSpeed();
            else if (s == 195)
                speedLate = sim.ComputeMeanSpeed();
        }

        Assert.True(speedMid > 0.25f, $"Expected active motion mid-morph, got {speedMid}");
        Assert.True(
            speedLate < speedMid,
            $"Expected deceleration toward finish (mid={speedMid}, late={speedLate})"
        );
    }

    [Fact]
    public void ProximityForStrengthMapsFullToDefaultAndZeroToScaled()
    {
        ObamifyOptions opts = ObamifyOptions.Default;
        long full = opts.ProximityForStrength(1.0);
        long half = opts.ProximityForStrength(0.5);
        long zero = opts.ProximityForStrength(0.0);

        Assert.Equal(13, full);
        Assert.Equal(78, zero);
        Assert.True(zero > half && half > full);

        var effect = new ObamifyEffect(opts);
        Assert.Equal(1.0, effect.Strength, 5);
        effect.Strength = -5.0;
        Assert.Equal(0.0, effect.Strength, 5);
        effect.Strength = 5.0;
        Assert.Equal(1.0, effect.Strength, 5);
        effect.Strength = double.NaN;
        Assert.Equal(1.0, effect.Strength, 5);
    }

    [Fact]
    public void CreateCustomTargetProducesUniformWeightsAndEffectUsesIt()
    {
        const int n = 32;
        byte[] rgb = new byte[n * n * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = 200;
            rgb[i + 1] = 40;
            rgb[i + 2] = 20;
        }

        ObamifyTarget custom = ObamifyAssets.CreateCustomTarget(n, rgb);
        Assert.Equal(n, custom.Size);
        Assert.Equal(rgb.Length, custom.Rgb.Length);
        Assert.All(custom.Weights, w => Assert.Equal(255, w));

        var clock = new ManualTimeProvider();
        ObamifyOptions opts = ObamifyOptions.Default with { GridSize = 48, MaxGenerations = 12 };
        var effect = new ObamifyEffect(opts, clock, runSolverSynchronously: true)
        {
            CustomTarget = custom,
        };

        var dims = new FrameDimensions(160, 90);
        byte[] frame = MakeColorfulYuvFrame(dims);
        byte[] output = new byte[dims.Yuv420Length];

        effect.Trigger();
        Assert.True(effect.TryApply(frame, output, new EffectFrameContext(dims, TimeSpan.Zero)));

        for (int i = 0; i < 60; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(80));
            Assert.True(
                effect.TryApply(frame, output, new EffectFrameContext(dims, TimeSpan.Zero))
            );
        }

        Assert.Equal(16, output[0]); // Centered 1:1 square surrounded by black pillarboxes.
        Assert.NotNull(effect.CustomTarget);
        effect.CustomTarget = null;
        Assert.Null(effect.CustomTarget);
    }

    [Fact]
    public void ObamifyEffectToggleLifecycleAndPipelineChainingWithSpin()
    {
        var clock = new ManualTimeProvider();
        ObamifyOptions obOpts = ObamifyOptions.Default with { GridSize = 32, MaxGenerations = 18 };
        var obamify = new ObamifyEffect(obOpts, clock, runSolverSynchronously: true);
        var spin = new SpinThatShitEffect(
            new SpinOptions(TimeSpan.FromMilliseconds(1000)),
            clock,
            new Random(7)
        );
        var pipeline = new EffectPipeline([obamify, spin]);

        var dims = new FrameDimensions(160, 90);
        byte[] liveFrame = MakeColorfulYuvFrame(dims);

        // Inactive initially.
        _ = pipeline.ProcessFrame(
            liveFrame,
            dims,
            FrameTransform.Identity,
            TimeSpan.Zero,
            out bool idleApplied
        );
        Assert.False(idleApplied);
        Assert.False(obamify.IsActive);

        // Trigger Obamify: captures & solves synchronously in test mode, returns frozen first frame.
        obamify.Trigger();
        Assert.True(obamify.IsActive);

        ReadOnlySpan<byte> firstOut = pipeline.ProcessFrame(
            liveFrame,
            dims,
            FrameTransform.Identity,
            TimeSpan.Zero,
            out bool frozenApplied
        );
        Assert.True(frozenApplied);
        Assert.Equal(liveFrame, firstOut.ToArray());

        // Subsequent live frames change color completely, yet Obamify morphs from frozen snapshot instead.
        byte[] greenFrame = new byte[dims.Yuv420Length];
        greenFrame.AsSpan(0, dims.YPlaneLength).Fill(180);
        greenFrame.AsSpan(dims.YPlaneLength).Fill(40);

        for (int i = 0; i < 80; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(55));
            _ = pipeline.ProcessFrame(
                greenFrame,
                dims,
                FrameTransform.Identity,
                TimeSpan.Zero,
                out bool morphApplied
            );
            Assert.True(morphApplied);
        }

        // Now trigger SpinThatShit while still Obamified! Both effects must apply cleanly together.
        spin.Trigger();
        Assert.True(obamify.IsActive);
        Assert.True(spin.IsActive);
        Assert.True(pipeline.HasActiveEffect);

        clock.Advance(TimeSpan.FromMilliseconds(450));
        ReadOnlySpan<byte> chainedOut = pipeline.ProcessFrame(
            greenFrame,
            dims,
            FrameTransform.Identity,
            TimeSpan.Zero,
            out bool chainedApplied
        );
        Assert.True(chainedApplied);
        Assert.Equal(16, chainedOut[0]); // Black border from 3D zoomed-out Spin around Obamified image.

        // Second Trigger() toggles Obamify off immediately while spin can keep running or finish.
        obamify.Trigger();
        Assert.False(obamify.IsActive);

        clock.Advance(TimeSpan.FromMilliseconds(700));
        _ = pipeline.ProcessFrame(
            greenFrame,
            dims,
            FrameTransform.Identity,
            TimeSpan.Zero,
            out bool afterApplied
        );
        Assert.False(afterApplied);
        Assert.False(pipeline.HasActiveEffect);
    }

    private static byte[] MakeColorfulYuvFrame(FrameDimensions dims)
    {
        byte[] yuv = new byte[dims.Yuv420Length];
        int yLen = dims.YPlaneLength;
        int cLen = dims.ChromaPlaneLength;

        for (int y = 0; y < dims.Height; y++)
        {
            for (int x = 0; x < dims.Width; x++)
                yuv[y * dims.Width + x] = (byte)(
                    30 + (x * 180 / dims.Width) ^ (y * 37 / dims.Height)
                );
        }

        for (int cy = 0; cy < dims.ChromaHeight; cy++)
        {
            for (int cx = 0; cx < dims.ChromaWidth; cx++)
            {
                int idx = cy * dims.ChromaWidth + cx;
                yuv[yLen + idx] = (byte)(64 + cx * 128 / dims.ChromaWidth);
                yuv[yLen + cLen + idx] = (byte)(64 + cy * 128 / dims.ChromaHeight);
            }
        }

        return yuv;
    }
}
