using System.Numerics;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Vision;
using Xunit;

namespace SlabCam.Tests;

public sealed class VisionTests
{
    private static readonly FrameDimensions Dims = new(320, 180);

    private static byte[] GrayFrame(byte luma = 90)
    {
        byte[] frame = new byte[Dims.Yuv420Length];
        frame.AsSpan(0, Dims.YPlaneLength).Fill(luma);
        frame.AsSpan(Dims.YPlaneLength).Fill(128);
        return frame;
    }

    private static Face FaceAt(float x, float y, float size) =>
        new(
            new NormRect(x - size / 2, y - size / 2, size, size),
            new Vector2(x - size / 5, y - size / 8),
            new Vector2(x + size / 5, y - size / 8),
            new Vector2(x, y + size / 10),
            0.9f
        );

    private static EffectFrameContext At(double ms) => new(Dims, TimeSpan.FromMilliseconds(ms));

    [Fact]
    public void EmbeddedModelsLoadAndFindNothingInAnEmptyFrame()
    {
        using var faces = new FaceDetector();
        using var palms = new PalmDetector();

        Assert.Empty(faces.Detect(GrayFrame(), Dims));
        Assert.Empty(palms.Detect(GrayFrame(), Dims));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(300)]
    [InlineData(640)]
    public void FaceModelRunsAtAnyResolutionAndOnARegion(int size)
    {
        using var faces = new FaceDetector();

        Assert.Empty(faces.Detect(GrayFrame(), Dims, 0.6f, size));
        Assert.Empty(
            faces.Detect(GrayFrame(), Dims, 0.6f, size, new NormRect(-0.2f, 0.1f, 0.6f, 1.2f))
        );
    }

    [Fact]
    public void FaceFollowMovesTheUsersCropToTheFace()
    {
        using var tracker = new VisionTracker();
        var effects = VisionEffects.Create(tracker);
        effects.FaceFollow.Enabled = true;
        var pipeline = new EffectPipeline([effects.FaceFollow], [], tracker);
        // A face on the right; the user's crop is the left half.
        var userCrop = new FrameTransform(new CropRect(0, 0.25, 0.5, 0.5));
        byte[] frame = GrayFrame();

        for (int i = 0; i <= 60; i++)
        {
            var at = TimeSpan.FromMilliseconds(i * 50);
            tracker.Publish(new VisionResult(at, Dims, [FaceAt(0.75f, 0.5f, 0.2f)], []));
            pipeline.ProcessFrame(frame, Dims, userCrop, at, out _);
        }

        CropRect crop = effects.FaceFollow.CurrentCrop;
        Assert.Equal(0.5, crop.W, 3);
        Assert.Equal(0.5, crop.H, 3);
        Assert.Equal(0.75, crop.X + crop.W / 2, 0.01);
    }

    [Fact]
    public async Task TrackerPublishesResultsFromItsOwnThreadAndThrottles()
    {
        using var tracker = new VisionTracker();
        byte[] frame = GrayFrame();

        tracker.Submit(frame, Dims, TimeSpan.FromSeconds(1), VisionNeeds.Faces | VisionNeeds.Hands);
        for (int i = 0; i < 200 && tracker.Latest.Timestamp != TimeSpan.FromSeconds(1); i++)
            await Task.Delay(25);
        Assert.Equal(TimeSpan.FromSeconds(1), tracker.Latest.Timestamp);
        Assert.Equal(Dims, tracker.Latest.Dimensions);

        // Too soon after the last frame: skipped, so the published result stays the same.
        tracker.Submit(frame, Dims, TimeSpan.FromSeconds(1.01), VisionNeeds.Faces);
        await Task.Delay(200);
        Assert.Equal(TimeSpan.FromSeconds(1), tracker.Latest.Timestamp);
    }

    [Fact]
    public void PalmAnchorsMatchTheModelOutput() =>
        Assert.Equal(2016, PalmDetector.BuildAnchors().Length);

    [Fact]
    public void LetterboxMapsModelPixelsBackToTheFrame()
    {
        float[] tensor = new float[3 * 64 * 64];
        Letterbox box = FrameSampler.Fill(GrayFrame(), Dims, tensor, 64, false, true, 255);

        // 320x180 fits 64 wide, 36 tall, centred with 14 rows of padding above and below.
        Assert.Equal(14, box.PadY, 3);
        Assert.Equal(new Vector2(0, 0), box.ToFrame(0, 14));
        Assert.Equal(new Vector2(1, 1), box.ToFrame(64, 50));
        Assert.Equal(0, tensor[0]);
        Assert.Equal(90, tensor[20 * 64 + 32], 0);
    }

    [Fact]
    public void RegionLetterboxSamplesOnlyThatPartAndMapsBack()
    {
        // A bright left half; the region is the middle quarter, straddling the edge.
        byte[] frame = GrayFrame();
        for (int y = 0; y < Dims.Height; y++)
            frame.AsSpan(y * Dims.Width, Dims.Width / 2).Fill(230);
        float[] tensor = new float[3 * 32 * 32];
        var region = new NormRect(0.25f, 0.25f, 0.5f, 0.5f);

        Letterbox box = FrameSampler.Fill(frame, Dims, tensor, 32, false, true, 255, region);

        Vector2 topLeft = box.ToFrame(0, box.PadY);
        Assert.Equal(0.25f, topLeft.X, 3);
        Assert.Equal(0.25f, topLeft.Y, 3);
        Assert.Equal(0.75f, box.ToFrame(32, 32 - box.PadY).X, 3);
        int row = 16 * 32;
        Assert.True(tensor[row + 4] > 200, "left of the region is the bright half");
        Assert.True(tensor[row + 28] < 120, "right of the region is the grey half");
    }

    [Fact]
    public void ResultsGoStaleAndOnlyDescribeTheirOwnFrameSize()
    {
        var result = new VisionResult(
            TimeSpan.FromSeconds(1),
            Dims,
            [FaceAt(0.5f, 0.5f, 0.2f)],
            []
        );

        Assert.NotNull(result.FaceFor(At(1500)));
        Assert.Null(result.FaceFor(At(2500)));
        Assert.Null(
            result.FaceFor(
                new EffectFrameContext(new FrameDimensions(640, 360), TimeSpan.FromSeconds(1.5))
            )
        );
    }

    private static int RunSweep(
        SlapDetector slap,
        VisionTracker tracker,
        double durationMs,
        bool handSeen,
        double startMs = 100
    )
    {
        int slaps = 0;
        slap.Slapped += () => slaps++;
        if (handSeen)
            tracker.Publish(
                new VisionResult(
                    TimeSpan.FromMilliseconds(startMs - 100),
                    Dims,
                    [],
                    [new Hand(new NormRect(0.1f, 0.4f, 0.1f, 0.1f), 0.9f)]
                )
            );

        // A bright bar a fifth of the frame wide sweeps left to right at 30 fps.
        const int frames = 30;
        double frameMs = 1000.0 / 30;
        int sweepFrames = (int)(durationMs / frameMs);
        for (int i = 0; i < frames; i++)
        {
            byte[] frame = GrayFrame();
            float progress = Math.Clamp((float)i / sweepFrames, 0, 1);
            int left = (int)(progress * Dims.Width * 0.8f);
            for (int y = 0; y < Dims.Height; y++)
                frame.AsSpan(y * Dims.Width + left, Dims.Width / 5).Fill(230);
            slap.Analyze(frame, At(startMs + i * frameMs));
        }
        return slaps;
    }

    [Fact]
    public void FastSweepAfterAHandIsSeenIsASlap()
    {
        var tracker = new VisionTracker();
        var slap = new SlapDetector(tracker) { Enabled = true };

        Assert.Equal(1, RunSweep(slap, tracker, durationMs: 300, handSeen: true));
    }

    [Fact]
    public void ANewStreamSessionForgetsTheLastOnesHandAndCooldown()
    {
        var tracker = new VisionTracker();
        var slap = new SlapDetector(tracker) { Enabled = true };

        Assert.Equal(1, RunSweep(slap, tracker, 300, handSeen: true, startMs: 60_000));
        // The next session's clock starts at zero again.
        Assert.Equal(0, RunSweep(slap, tracker, 300, handSeen: false));
        Assert.Equal(1, RunSweep(slap, tracker, 300, handSeen: true));
    }

    [Fact]
    public void SweepWithoutAHandOrTooSlowIsNotASlap()
    {
        var tracker = new VisionTracker();
        Assert.Equal(
            0,
            RunSweep(new SlapDetector(tracker) { Enabled = true }, tracker, 300, handSeen: false)
        );

        var slowTracker = new VisionTracker();
        Assert.Equal(
            0,
            RunSweep(
                new SlapDetector(slowTracker) { Enabled = true },
                slowTracker,
                3000,
                handSeen: true
            )
        );
    }

    [Fact]
    public void PipelineRunsTheTrackerOnlyWhileSomethingNeedsIt()
    {
        var tracker = new VisionTracker();
        var effects = VisionEffects.Create(tracker);
        var pipeline = new EffectPipeline([effects.BigHead], [effects.Slap], tracker);
        byte[] frame = GrayFrame();

        pipeline.ProcessFrame(
            frame,
            Dims,
            FrameTransform.Identity,
            TimeSpan.Zero,
            out bool applied
        );
        Assert.False(applied);
        Assert.Equal(VisionNeeds.None, effects.BigHead.VisionNeeds | effects.Slap.VisionNeeds);

        effects.Slap.Enabled = true;
        Assert.Equal(VisionNeeds.Faces | VisionNeeds.Hands, effects.Slap.VisionNeeds);
        // The costly hand search runs only for a gesture, never just to draw the overlay.
        effects.Tracking.Enabled = true;
        Assert.Equal(VisionNeeds.Faces, effects.Tracking.VisionNeeds);
        tracker.Dispose();
    }

    [Fact]
    public void FollowSearchStaysNearARecentFaceUntilAFullSearchIsDue()
    {
        var face = new VisionResult(TimeSpan.Zero, Dims, [FaceAt(0.5f, 0.4f, 0.2f)], []);
        TimeSpan soon = TimeSpan.FromMilliseconds(100);

        NormRect region = VisionTracker.FollowRegion(face, Dims, soon, TimeSpan.Zero)!.Value;
        // A square in pixels around the face, wide enough for the head to move between runs.
        Assert.Equal(region.W * Dims.Width, region.H * Dims.Height, 1);
        Assert.Equal(0.5f, region.Center.X, 3);
        Assert.Equal(0.4f, region.Center.Y, 3);
        Assert.True(region.W > 0.2f * 2);

        // No full search yet, one due, a stale face, no face, or another frame size: whole frame.
        Assert.Null(VisionTracker.FollowRegion(face, Dims, soon, null));
        Assert.Null(
            VisionTracker.FollowRegion(
                face,
                Dims,
                TimeSpan.FromSeconds(2.1),
                TimeSpan.FromSeconds(0.1)
            )
        );
        Assert.Null(
            VisionTracker.FollowRegion(
                face,
                Dims,
                TimeSpan.FromSeconds(1.5),
                TimeSpan.FromSeconds(1)
            )
        );
        Assert.Null(VisionTracker.FollowRegion(VisionResult.Empty, Dims, soon, TimeSpan.Zero));
        Assert.Null(
            VisionTracker.FollowRegion(face, new FrameDimensions(320, 240), soon, TimeSpan.Zero)
        );
    }

    [Fact]
    public void FaceFollowStartsFromTheUsersViewEachTimeItIsSwitchedOn()
    {
        using var tracker = new VisionTracker();
        var effects = VisionEffects.Create(tracker);
        var pipeline = new EffectPipeline([effects.FaceFollow], [], tracker);
        byte[] frame = GrayFrame();
        void Run(int fromMs, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                var at = TimeSpan.FromMilliseconds(fromMs + i * 50);
                tracker.Publish(new VisionResult(at, Dims, [FaceAt(0.8f, 0.5f, 0.2f)], []));
                pipeline.ProcessFrame(frame, Dims, FrameTransform.Identity, at, out _);
            }
        }

        effects.FaceFollow.Enabled = true;
        Run(0, 60);
        Assert.True(effects.FaceFollow.CurrentCrop.W < 0.9, "zoomed in on the face");

        effects.FaceFollow.Enabled = false;
        effects.FaceFollow.Enabled = true;
        Run(10_000, 1);
        // One frame in, the crop has only begun to glide from the full frame.
        Assert.True(effects.FaceFollow.CurrentCrop.W > 0.9);
    }

    [Fact]
    public void BigHeadOnlyChangesPixelsInsideTheBulge()
    {
        var tracker = new VisionTracker();
        var bigHead = new BigHeadEffect(tracker) { Enabled = true };
        byte[] frame = GrayFrame();
        for (int i = 0; i < Dims.YPlaneLength; i++)
            frame[i] = (byte)(i * 7 % 251);
        byte[] output = new byte[frame.Length];

        Assert.False(bigHead.TryApply(frame, output, At(0)));
        tracker.Publish(new VisionResult(TimeSpan.Zero, Dims, [FaceAt(0.5f, 0.5f, 0.2f)], []));
        Assert.True(bigHead.TryApply(frame, output, At(10)));

        Assert.Equal(frame[5 * Dims.Width + 5], output[5 * Dims.Width + 5]);
        int centre = 81 * Dims.Width + 160;
        Assert.NotEqual(
            frame.AsSpan(centre - 20, 40).ToArray(),
            output.AsSpan(centre - 20, 40).ToArray()
        );
    }

    private static int GlassesTop(byte[] output)
    {
        for (int y = 0; y < Dims.Height; y++)
        {
            if (output.AsSpan(y * Dims.Width, Dims.Width).IndexOf((byte)16) >= 0)
                return y;
        }
        return -1;
    }

    [Fact]
    public void DealWithItStaysOnUntilSwitchedOffThenLiftsAway()
    {
        var tracker = new VisionTracker();
        var glasses = new DealWithItEffect(tracker);
        byte[] frame = GrayFrame();
        byte[] output = new byte[frame.Length];
        Assert.All(DealWithItEffect.Glasses, row =>
            Assert.Equal(DealWithItEffect.Glasses[0].Length, row.Length)
        );

        glasses.Trigger();
        Assert.True(glasses.IsOn);
        for (int ms = 0; ms <= 30_000; ms += 100)
        {
            tracker.Publish(
                new VisionResult(
                    TimeSpan.FromMilliseconds(ms),
                    Dims,
                    [FaceAt(0.5f, 0.5f, 0.4f)],
                    []
                )
            );
            Assert.True(glasses.TryApply(frame, output, At(ms + 10)) || ms == 0);
        }
        int resting = GlassesTop(output);
        Assert.InRange(resting, 50, 90);

        glasses.Trigger();
        Assert.False(glasses.IsOn);
        Assert.True(glasses.IsActive);
        Assert.True(glasses.TryApply(frame, output, At(30_200)));
        Assert.True(GlassesTop(output) < resting);
        Assert.True(glasses.TryApply(frame, output, At(30_400)));
        Assert.False(glasses.TryApply(frame, output, At(30_600)));
        Assert.False(glasses.IsActive);
    }

    [Fact]
    public void SwitchingOffMidDropReversesFromWhereTheGlassesAre()
    {
        var tracker = new VisionTracker();
        var glasses = new DealWithItEffect(tracker);
        byte[] frame = GrayFrame();
        byte[] output = new byte[frame.Length];
        tracker.Publish(new VisionResult(TimeSpan.Zero, Dims, [FaceAt(0.5f, 0.6f, 0.4f)], []));

        glasses.Trigger();
        glasses.TryApply(frame, output, At(10));
        glasses.TryApply(frame, output, At(500));
        int midDrop = GlassesTop(output);
        glasses.Trigger();
        Assert.True(glasses.TryApply(frame, output, At(550)));
        int reversing = GlassesTop(output);

        Assert.True(
            reversing <= midDrop,
            $"expected the glasses to rise from {midDrop}, got {reversing}"
        );
        Assert.True(reversing >= 0 || midDrop < 0);
    }

    [Fact]
    public void DealWithItGivesUpWithoutAFace()
    {
        var glasses = new DealWithItEffect(new VisionTracker());
        byte[] frame = GrayFrame();
        byte[] output = new byte[frame.Length];
        bool? lastReported = null;
        glasses.ActiveChanged += on => lastReported = on;

        glasses.Trigger();
        Assert.False(glasses.TryApply(frame, output, At(0)));
        Assert.False(glasses.TryApply(frame, output, At(2000)));
        Assert.False(glasses.IsActive);
        Assert.False(lastReported);
    }

    [Fact]
    public void VerticalSweepIsNotASlap()
    {
        var tracker = new VisionTracker();
        var slap = new SlapDetector(tracker) { Enabled = true };
        int slaps = 0;
        slap.Slapped += () => slaps++;
        tracker.Publish(
            new VisionResult(
                TimeSpan.Zero,
                Dims,
                [],
                [new Hand(new NormRect(0.1f, 0.4f, 0.1f, 0.1f), 0.9f)]
            )
        );

        // A bar sweeping diagonally, mostly downwards, moves its centre sideways too.
        for (int i = 0; i < 12; i++)
        {
            byte[] frame = GrayFrame();
            int top = i * (Dims.Height - 30) / 11;
            int left = i * 120 / 11;
            for (int y = top; y < top + 30; y++)
                frame.AsSpan(y * Dims.Width + left, Dims.Width / 2).Fill(230);
            slap.Analyze(frame, At(100 + i * 33));
        }
        Assert.Equal(0, slaps);
    }

    [Fact]
    public void TuningValuesClampAndResetToDefaults()
    {
        var tracker = new VisionTracker();
        TuningGroup group = VisionEffects.Create(tracker).Slap.Tuning;
        TuningParameter travel = group.Parameters[0];

        travel.Value = 99;
        Assert.Equal(travel.Max, travel.Value);
        group.ResetToDefaults();
        Assert.Equal(travel.Default, travel.Value);

        TuningParameter resolution = tracker.Tuning.Parameters.Single(p =>
            p.Key == "vision.resolution"
        );
        resolution.Value = 300;
        Assert.Equal(288, resolution.Value);
        resolution.Value = 10;
        Assert.Equal(64, resolution.Value);

        var effects = VisionEffects.Create(tracker);
        foreach (
            ITunable effect in (ITunable[])
                [effects.FaceFollow, effects.BigHead, effects.DealWithIt, effects.Slap, tracker]
        )
            Assert.Contains(effect.Tuning.Parameters, p => p.IsCommon);
        Assert.All(VisionEffects.Create(tracker).Tuning.SelectMany(g => g.Parameters), p =>
            Assert.InRange(p.Default, p.Min, p.Max)
        );
    }

    [Fact]
    public void TrackingOverlayDrawsOnThePreviewButNeverTheFeed()
    {
        var tracker = new VisionTracker();
        var effects = VisionEffects.Create(tracker);
        var pipeline = new EffectPipeline([effects.BigHead], [], tracker, [effects.Tracking]);
        effects.Tracking.Enabled = true;
        tracker.Publish(new VisionResult(TimeSpan.Zero, Dims, [FaceAt(0.5f, 0.5f, 0.3f)], []));
        byte[] frame = GrayFrame();

        ReadOnlySpan<byte> feed = pipeline.ProcessFrame(
            frame,
            Dims,
            FrameTransform.Identity,
            TimeSpan.FromMilliseconds(10),
            out bool applied
        );
        Assert.False(applied);
        Assert.True(feed.SequenceEqual(GrayFrame()));

        Assert.True(pipeline.HasPreviewOverlay);
        byte[] preview = GrayFrame();
        pipeline.DrawPreviewOverlays(preview, Dims, TimeSpan.FromMilliseconds(10));
        Assert.False(preview.AsSpan().SequenceEqual(GrayFrame()));
    }

    [Fact]
    public async Task TrackerUnloadsCleanlyAndCanReload()
    {
        using var tracker = new VisionTracker();
        byte[] frame = GrayFrame();

        tracker.Submit(frame, Dims, TimeSpan.FromSeconds(1), VisionNeeds.Faces);
        for (int i = 0; i < 200 && tracker.Latest.Timestamp != TimeSpan.FromSeconds(1); i++)
            await Task.Delay(25);
        Assert.Equal(TimeSpan.FromSeconds(1), tracker.Latest.Timestamp);

        tracker.Unload();
        Assert.Equal(default, tracker.Latest.Dimensions);

        tracker.Submit(frame, Dims, TimeSpan.FromSeconds(2), VisionNeeds.Faces);
        for (int i = 0; i < 200 && tracker.Latest.Timestamp != TimeSpan.FromSeconds(2); i++)
            await Task.Delay(25);
        Assert.Equal(TimeSpan.FromSeconds(2), tracker.Latest.Timestamp);
        Assert.Equal(Dims, tracker.Latest.Dimensions);
    }

    [Fact]
    public void BigHeadLumaMatchesScalarBilinearReference()
    {
        var tracker = new VisionTracker();
        var bigHead = new BigHeadEffect(tracker) { Enabled = true };
        byte[] frame = new byte[Dims.Yuv420Length];
        for (int i = 0; i < Dims.YPlaneLength; i++)
            frame[i] = (byte)((i * 29 + 17) & 0xFF);
        for (int i = 0; i < Dims.ChromaPlaneLength; i++)
        {
            frame[Dims.YPlaneLength + i] = (byte)((i * 19 + 40) & 0xFF);
            frame[Dims.YPlaneLength + Dims.ChromaPlaneLength + i] = (byte)((i * 23 + 90) & 0xFF);
        }

        byte[] output = new byte[frame.Length];
        Face face = FaceAt(0.5f, 0.5f, 0.45f);
        tracker.Publish(new VisionResult(TimeSpan.Zero, Dims, [face], []));
        Assert.True(bigHead.TryApply(frame, output, At(10)));

        float cx = face.Box.Center.X * Dims.Width;
        float cy = (face.Box.Center.Y - face.Box.H * 0.1f) * Dims.Height;
        float radius = 0.85f * MathF.Max(face.Box.W * Dims.Width, face.Box.H * Dims.Height);
        float r2 = radius * radius;
        const float strength = 0.45f;

        ReadOnlySpan<byte> srcY = frame.AsSpan(0, Dims.YPlaneLength);
        for (int y = 0; y < Dims.Height; y++)
        {
            float dy = y + 0.5f - cy;
            for (int x = 0; x < Dims.Width; x++)
            {
                float dx = x + 0.5f - cx;
                float d2 = dx * dx + dy * dy;
                byte expected = frame[y * Dims.Width + x];
                if (d2 < r2)
                {
                    float scale = 1f - strength * (1f - d2 / r2);
                    expected = I420Drawing.SampleBilinear(
                        srcY,
                        Dims.Width,
                        Dims.Height,
                        cx + dx * scale - 0.5f,
                        cy + dy * scale - 0.5f
                    );
                }

                Assert.InRange(Math.Abs(output[y * Dims.Width + x] - expected), 0, 1);
            }
        }

        // Corners lie outside the bulge circle and must stay untouched in chroma as well.
        Assert.Equal(frame[Dims.YPlaneLength], output[Dims.YPlaneLength]);
        Assert.Equal(
            frame[Dims.YPlaneLength + Dims.ChromaPlaneLength],
            output[Dims.YPlaneLength + Dims.ChromaPlaneLength]
        );
    }
}
