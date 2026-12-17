using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SlabCam.Models;
using SlabCam.Processing;
using SlabCam.Vision;

namespace SlabCam.Effects;

/// <summary>An effect the user switches on and off, rather than triggers.</summary>
public abstract class ToggleVideoEffect : IVideoEffect, IVisionConsumer, ITunable
{
    private volatile bool _enabled;

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract TuningGroup Tuning { get; }

    /// <summary>Switching the effect on or off starts it fresh.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
                return;
            _enabled = value;
            Reset();
            ActiveChanged?.Invoke(value);
        }
    }

    public bool IsActive => _enabled;

    public virtual bool TakesCrop => false;

    public VisionNeeds VisionNeeds => _enabled ? VisionNeeds.Faces : VisionNeeds.None;

    public event Action<bool>? ActiveChanged;

    // Clears motion state; stopping the stream leaves the switch where the user put it.
    public virtual void Reset() { }

    public abstract bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    );

    /// <summary>Exponential smoothing factor for a frame interval and a time constant.</summary>
    internal static float Ease(TimeSpan elapsed, double timeConstantSeconds) =>
        (float)(
            1
            - Math.Exp(
                -Math.Clamp(elapsed.TotalSeconds, 0, 0.25) / Math.Max(timeConstantSeconds, 0.001)
            )
        );
}

/// <summary>Keeps your face framed: your own crop, or a zoomed one, glides after you.</summary>
public sealed class FaceFollowEffect(VisionTracker vision) : ToggleVideoEffect
{
    private readonly TuningParameter _zoom = new(
        "faceFollow.zoom",
        nameof(Labels.TuneZoom),
        1.1,
        4,
        1.8,
        "0.0×",
        common: true
    );
    private readonly TuningParameter _headroom = new(
        "faceFollow.headroom",
        nameof(Labels.TuneHeadroom),
        -0.5,
        1,
        0.3
    );
    private readonly TuningParameter _glide = new(
        "faceFollow.glide",
        nameof(Labels.TuneGlideTime),
        0.02,
        2,
        0.35
    );
    private readonly TuningParameter _deadZone = new(
        "faceFollow.deadZone",
        nameof(Labels.TuneDeadZone),
        0,
        0.2,
        0.03,
        "0.000"
    );
    private readonly TuningParameter _zoomOutAfter = new(
        "faceFollow.zoomOutAfter",
        nameof(Labels.TuneZoomOutAfter),
        0.3,
        10,
        2,
        "0.0"
    );

    private readonly FrameProcessor _processor = new();

    // Reset runs off the video thread, so the glide state is only touched under the lock.
    private readonly Lock _gate = new();
    private CropRect? _crop;
    private CropRect _target;
    private TimeSpan? _last;
    private TimeSpan? _lastFaceSeen;

    public override string Id => "face-follow";
    public override string DisplayName => "Face Follow";

    public override TuningGroup Tuning =>
        field ??= new(
            nameof(Labels.FaceFollow),
            [_zoom, _headroom, _glide, _deadZone, _zoomOutAfter]
        );

    /// <summary>The crop applied to the last frame, for drawing the preview overlay.</summary>
    public CropRect CurrentCrop
    {
        get
        {
            lock (_gate)
                return Enabled && _crop is { } crop ? crop : CropRect.FullFrame;
        }
    }

    // With a crop of the user's own, follow moves that crop instead of zooming inside it.
    public override bool TakesCrop => Enabled;

    public override void Reset()
    {
        lock (_gate)
            (_crop, _last, _lastFaceSeen) = (null, null, null);
    }

    public override bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    )
    {
        if (!Enabled)
            return false;

        TimeSpan now = context.Timestamp;
        CropRect home = context.UserCrop ?? CropRect.FullFrame;
        Face? face = vision.Latest.FaceFor(context);
        CropRect crop;
        lock (_gate)
        {
            // Fresh: start from the view the user had, so switching on never jumps.
            if (_crop is null)
                (_crop, _target) = (home, home);
            TimeSpan elapsed = _last is { } last ? now - last : TimeSpan.Zero;
            _last = now;

            if (face is not null)
            {
                _lastFaceSeen = now;
                // The user's crop keeps its size; without one, zoom sets the size.
                (double w, double h) = context.UserCrop is { } user
                    ? (user.W, user.H)
                    : (1 / _zoom.Value, 1 / _zoom.Value);
                Vector2 c = face.Box.Center;
                var next = CropRect.Clamped(
                    c.X - w / 2,
                    c.Y + face.Box.H * _headroom.Value - h / 2,
                    w,
                    h
                );
                // Detector jitter would make the crop swim; only move for real head movement.
                double dead = _deadZone.Value;
                if (
                    Math.Abs(next.X - _target.X) > dead
                    || Math.Abs(next.Y - _target.Y) > dead
                    || Math.Abs(next.W - _target.W) > dead * 1.5
                )
                    _target = next;
            }
            else if (
                _lastFaceSeen is not { } seen
                || (now - seen).TotalSeconds > _zoomOutAfter.Value
            )
            {
                _target = home;
            }

            float a = Ease(elapsed, _glide.Value);
            CropRect from = _crop.Value;
            crop = CropRect.Clamped(
                from.X + (_target.X - from.X) * a,
                from.Y + (_target.Y - from.Y) * a,
                from.W + (_target.W - from.W) * a,
                from.H + (_target.H - from.H) * a
            );
            _crop = crop;
        }
        if (crop.IsFullFrame)
            return false;

        _processor.TransformYuv420(
            inputYuv420,
            context.Dimensions,
            outputYuv420,
            context.Dimensions,
            new FrameTransform(crop)
        );
        return true;
    }
}

/// <summary>Inflates your head like a balloon, following your face.</summary>
public sealed class BigHeadEffect(VisionTracker vision) : ToggleVideoEffect
{
    private readonly TuningParameter _strength = new(
        "bigHead.strength",
        nameof(Labels.TuneStrength),
        0,
        0.85,
        0.45,
        common: true
    );
    private readonly TuningParameter _size = new(
        "bigHead.size",
        nameof(Labels.TuneBulgeSize),
        0.3,
        2.5,
        0.85,
        common: true
    );
    private readonly TuningParameter _lift = new(
        "bigHead.lift",
        nameof(Labels.TuneCentreLift),
        -0.5,
        0.5,
        0.1
    );
    private readonly TuningParameter _smoothing = new(
        "bigHead.smoothing",
        nameof(Labels.TuneSmoothing),
        0.01,
        1,
        0.12
    );

    private Vector2 _center;
    private float _radius;
    private TimeSpan _last;

    public override string Id => "big-head";
    public override string DisplayName => "Big Head";

    public override TuningGroup Tuning =>
        field ??= new(nameof(Labels.BigHead), [_strength, _size, _lift, _smoothing]);

    public override void Reset() => _radius = 0;

    public override bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    )
    {
        if (!Enabled)
            return false;

        FrameDimensions dims = context.Dimensions;
        TimeSpan elapsed = context.Timestamp - _last;
        _last = context.Timestamp;
        if (vision.Latest.FaceFor(context) is { } face)
        {
            var center = new Vector2(
                face.Box.Center.X * dims.Width,
                (face.Box.Center.Y - face.Box.H * _lift.F) * dims.Height
            );
            float radius = _size.F * MathF.Max(face.Box.W * dims.Width, face.Box.H * dims.Height);
            float a = _radius == 0 ? 1 : Ease(elapsed, _smoothing.Value);
            _center += (center - _center) * a;
            _radius += (radius - _radius) * a;
        }
        if (_radius < 8)
            return false;

        float strength = _strength.F;
        inputYuv420[..dims.Yuv420Length].CopyTo(outputYuv420);
        BulgeFrame(inputYuv420, outputYuv420, dims, _center, _radius, strength);
        return true;
    }

    // Magnifies the middle of the circle by 1/(1 - strength), easing back to 1:1 at its edge.
    private static unsafe void BulgeFrame(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        FrameDimensions dims,
        Vector2 center,
        float radius,
        float strength
    )
    {
        if (dims.Width < 2 || dims.Height < 2 || dims.ChromaWidth < 2 || dims.ChromaHeight < 2)
            return;

        int y0 = Math.Max(0, (int)(center.Y - radius));
        int y1 = Math.Min(dims.Height, (int)(center.Y + radius) + 1);
        Vector2 cCenter = center * 0.5f;
        float cRadius = radius * 0.5f;
        int cy0 = Math.Max(0, (int)(cCenter.Y - cRadius));
        int cy1 = Math.Min(dims.ChromaHeight, (int)(cCenter.Y + cRadius) + 1);
        if (y1 <= y0 && cy1 <= cy0)
            return;

        fixed (byte* srcPtr = src)
        fixed (byte* dstPtr = dst)
        {
            byte* srcU = srcPtr + dims.YPlaneLength;
            byte* srcV = srcU + dims.ChromaPlaneLength;
            byte* dstU = dstPtr + dims.YPlaneLength;
            byte* dstV = dstU + dims.ChromaPlaneLength;

            int yRows = Math.Max(0, y1 - y0);
            int cRows = Math.Max(0, cy1 - cy0);
            int strips =
                yRows >= 64 && Environment.ProcessorCount > 1
                    ? Math.Min(Environment.ProcessorCount, 4)
                    : 1;

            if (strips == 1)
            {
                if (yRows > 0)
                    BulgeLumaRows(
                        srcPtr,
                        dstPtr,
                        dims.Width,
                        dims.Height,
                        y0,
                        y1,
                        center.X,
                        center.Y,
                        radius,
                        strength
                    );
                if (cRows > 0)
                    BulgeChromaRows(
                        srcU,
                        srcV,
                        dstU,
                        dstV,
                        dims.ChromaWidth,
                        dims.ChromaHeight,
                        cy0,
                        cy1,
                        cCenter.X,
                        cCenter.Y,
                        cRadius,
                        strength
                    );
                return;
            }

            nint srcYAddr = (nint)srcPtr;
            nint dstYAddr = (nint)dstPtr;
            nint srcUAddr = (nint)srcU;
            nint srcVAddr = (nint)srcV;
            nint dstUAddr = (nint)dstU;
            nint dstVAddr = (nint)dstV;
            int yPerStrip = (yRows + strips - 1) / strips;
            int cPerStrip = (cRows + strips - 1) / strips;

            Parallel.For(0, strips, s =>
            {
                int sy0 = y0 + s * yPerStrip;
                if (sy0 < y1)
                    BulgeLumaRows(
                        (byte*)srcYAddr,
                        (byte*)dstYAddr,
                        dims.Width,
                        dims.Height,
                        sy0,
                        Math.Min(y1, sy0 + yPerStrip),
                        center.X,
                        center.Y,
                        radius,
                        strength
                    );

                int scy0 = cy0 + s * cPerStrip;
                if (scy0 < cy1)
                    BulgeChromaRows(
                        (byte*)srcUAddr,
                        (byte*)srcVAddr,
                        (byte*)dstUAddr,
                        (byte*)dstVAddr,
                        dims.ChromaWidth,
                        dims.ChromaHeight,
                        scy0,
                        Math.Min(cy1, scy0 + cPerStrip),
                        cCenter.X,
                        cCenter.Y,
                        cRadius,
                        strength
                    );
            });
        }
    }

    private static (int Rx0, int Rx1) InscribedSpan(float dy, float r2, float cx, int width)
    {
        float halfSpan = MathF.Sqrt(r2 - dy * dy);
        int rx0 = Math.Max(0, (int)MathF.Ceiling(cx - halfSpan - 0.5f));
        int rx1 = Math.Min(width, (int)MathF.Floor(cx + halfSpan - 0.5f) + 1);
        while (rx0 < rx1)
        {
            float dx = rx0 + 0.5f - cx;
            if (dx * dx + dy * dy < r2)
                break;
            rx0++;
        }
        while (rx1 > rx0)
        {
            float dx = (rx1 - 1) + 0.5f - cx;
            if (dx * dx + dy * dy < r2)
                break;
            rx1--;
        }
        return (rx0, rx1);
    }

    private static unsafe void BulgeLumaRows(
        byte* srcPtr,
        byte* dstPtr,
        int width,
        int height,
        int y0,
        int y1,
        float cx,
        float cy,
        float radius,
        float strength
    )
    {
        float r2 = radius * radius;
        float baseScale = 1f - strength;
        float invR2Strength = strength / r2;
        float xMax = Math.Max(0f, width - 1.001f);
        float yMax = Math.Max(0f, height - 1.001f);
        int* offs = stackalloc int[8];

        Vector256<float> vStep = Vector256.Create(8f);
        Vector256<float> vZero = Vector256<float>.Zero;
        Vector256<float> vHalf = Vector256.Create(0.5f);
        Vector256<float> vXMax = Vector256.Create(xMax);
        Vector256<float> vYMax = Vector256.Create(yMax);
        Vector256<float> vCx = Vector256.Create(cx);
        Vector256<float> vCy = Vector256.Create(cy);
        Vector256<float> vBaseScale = Vector256.Create(baseScale);
        Vector256<float> vInvR2Strength = Vector256.Create(invR2Strength);
        Vector256<float> vLaneOffsets = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
        Vector256<int> vWidth = Vector256.Create(width);

        for (int y = y0; y < y1; y++)
        {
            float dy = y + 0.5f - cy;
            if (dy * dy >= r2)
                continue;

            (int rx0, int rx1) = InscribedSpan(dy, r2, cx, width);
            if (rx0 >= rx1)
                continue;

            byte* dstRow = dstPtr + y * width;
            int x = rx0;

            if (Avx2.IsSupported && rx1 - x >= 8)
            {
                Vector256<float> vDy = Vector256.Create(dy);
                Vector256<float> vDy2 = Avx.Multiply(vDy, vDy);
                Vector256<float> vDx = Avx.Add(Vector256.Create(x + 0.5f - cx), vLaneOffsets);
                int limit = rx1 - 8;

                for (; x <= limit; x += 8)
                {
                    Vector256<float> d2 = Avx.Add(Avx.Multiply(vDx, vDx), vDy2);
                    Vector256<float> scale = Avx.Add(vBaseScale, Avx.Multiply(d2, vInvR2Strength));
                    Vector256<float> sx = Avx.Max(
                        vZero,
                        Avx.Min(vXMax, Avx.Subtract(Avx.Add(vCx, Avx.Multiply(vDx, scale)), vHalf))
                    );
                    Vector256<float> sy = Avx.Max(
                        vZero,
                        Avx.Min(vYMax, Avx.Subtract(Avx.Add(vCy, Avx.Multiply(vDy, scale)), vHalf))
                    );

                    Vector256<int> ix = Avx.ConvertToVector256Int32WithTruncation(sx);
                    Vector256<int> iy = Avx.ConvertToVector256Int32WithTruncation(sy);
                    Vector256<float> fx = Avx.Subtract(sx, Avx.ConvertToVector256Single(ix));
                    Vector256<float> fy = Avx.Subtract(sy, Avx.ConvertToVector256Single(iy));

                    Avx2.Add(Avx2.MultiplyLow(iy, vWidth), ix).Store(offs);

                    byte* p0 = srcPtr + offs[0];
                    byte* p1 = srcPtr + offs[1];
                    byte* p2 = srcPtr + offs[2];
                    byte* p3 = srcPtr + offs[3];
                    byte* p4 = srcPtr + offs[4];
                    byte* p5 = srcPtr + offs[5];
                    byte* p6 = srcPtr + offs[6];
                    byte* p7 = srcPtr + offs[7];

                    ushort t0 = *(ushort*)p0;
                    ushort b0 = *(ushort*)(p0 + width);
                    ushort t1 = *(ushort*)p1;
                    ushort b1 = *(ushort*)(p1 + width);
                    ushort t2 = *(ushort*)p2;
                    ushort b2 = *(ushort*)(p2 + width);
                    ushort t3 = *(ushort*)p3;
                    ushort b3 = *(ushort*)(p3 + width);
                    ushort t4 = *(ushort*)p4;
                    ushort b4 = *(ushort*)(p4 + width);
                    ushort t5 = *(ushort*)p5;
                    ushort b5 = *(ushort*)(p5 + width);
                    ushort t6 = *(ushort*)p6;
                    ushort b6 = *(ushort*)(p6 + width);
                    ushort t7 = *(ushort*)p7;
                    ushort b7 = *(ushort*)(p7 + width);

                    Vector256<float> p00 = Avx.ConvertToVector256Single(
                        Vector256.Create(
                            t0 & 0xFF,
                            t1 & 0xFF,
                            t2 & 0xFF,
                            t3 & 0xFF,
                            t4 & 0xFF,
                            t5 & 0xFF,
                            t6 & 0xFF,
                            t7 & 0xFF
                        )
                    );
                    Vector256<float> p01 = Avx.ConvertToVector256Single(
                        Vector256.Create(
                            t0 >> 8,
                            t1 >> 8,
                            t2 >> 8,
                            t3 >> 8,
                            t4 >> 8,
                            t5 >> 8,
                            t6 >> 8,
                            t7 >> 8
                        )
                    );
                    Vector256<float> p10 = Avx.ConvertToVector256Single(
                        Vector256.Create(
                            b0 & 0xFF,
                            b1 & 0xFF,
                            b2 & 0xFF,
                            b3 & 0xFF,
                            b4 & 0xFF,
                            b5 & 0xFF,
                            b6 & 0xFF,
                            b7 & 0xFF
                        )
                    );
                    Vector256<float> p11 = Avx.ConvertToVector256Single(
                        Vector256.Create(
                            b0 >> 8,
                            b1 >> 8,
                            b2 >> 8,
                            b3 >> 8,
                            b4 >> 8,
                            b5 >> 8,
                            b6 >> 8,
                            b7 >> 8
                        )
                    );

                    Vector256<float> top = Avx.Add(p00, Avx.Multiply(Avx.Subtract(p01, p00), fx));
                    Vector256<float> bot = Avx.Add(p10, Avx.Multiply(Avx.Subtract(p11, p10), fx));
                    Vector256<int> res = Avx.ConvertToVector256Int32WithTruncation(
                        Avx.Add(Avx.Add(top, Avx.Multiply(Avx.Subtract(bot, top), fy)), vHalf)
                    );

                    Vector256<short> packed16 = Avx2.PackSignedSaturate(res, res);
                    Vector128<short> lo16 = Avx2.Permute4x64(packed16.AsInt64(), 0b00_00_10_00)
                        .AsInt16()
                        .GetLower();
                    Vector128<byte> packed8 = Sse2.PackUnsignedSaturate(lo16, lo16);
                    *(ulong*)(dstRow + x) = packed8.AsUInt64().GetElement(0);
                    vDx = Avx.Add(vDx, vStep);
                }
            }

            for (; x < rx1; x++)
            {
                float dx = x + 0.5f - cx;
                float d2 = dx * dx + dy * dy;
                float scale = baseScale + d2 * invR2Strength;
                float sx = Math.Clamp(cx + dx * scale - 0.5f, 0f, xMax);
                float sy = Math.Clamp(cy + dy * scale - 0.5f, 0f, yMax);
                int ix = (int)sx;
                int iy = (int)sy;
                float fx = sx - ix;
                float fy = sy - iy;
                byte* p = srcPtr + iy * width + ix;
                float top = p[0] + (p[1] - p[0]) * fx;
                float bottom = p[width] + (p[width + 1] - p[width]) * fx;
                dstRow[x] = (byte)(top + (bottom - top) * fy + 0.5f);
            }
        }
    }

    private static unsafe void BulgeChromaRows(
        byte* srcU,
        byte* srcV,
        byte* dstU,
        byte* dstV,
        int cWidth,
        int cHeight,
        int cy0,
        int cy1,
        float cx,
        float cy,
        float cRadius,
        float strength
    )
    {
        float r2 = cRadius * cRadius;
        float baseScale = 1f - strength;
        float invR2Strength = strength / r2;
        float cXMax = Math.Max(0f, cWidth - 1.001f);
        float cYMax = Math.Max(0f, cHeight - 1.001f);
        int* offs = stackalloc int[8];

        Vector256<float> vStep = Vector256.Create(8f);
        Vector256<float> vZero = Vector256<float>.Zero;
        Vector256<float> vXMax = Vector256.Create(cXMax);
        Vector256<float> vYMax = Vector256.Create(cYMax);
        Vector256<float> vCx = Vector256.Create(cx);
        Vector256<float> vCy = Vector256.Create(cy);
        Vector256<float> vBaseScale = Vector256.Create(baseScale);
        Vector256<float> vInvR2Strength = Vector256.Create(invR2Strength);
        Vector256<float> vLaneOffsets = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
        Vector256<int> vWidth = Vector256.Create(cWidth);

        for (int y = cy0; y < cy1; y++)
        {
            float dy = y + 0.5f - cy;
            if (dy * dy >= r2)
                continue;

            (int rx0, int rx1) = InscribedSpan(dy, r2, cx, cWidth);
            if (rx0 >= rx1)
                continue;

            int rowOff = y * cWidth;
            byte* dstURow = dstU + rowOff;
            byte* dstVRow = dstV + rowOff;
            int x = rx0;

            if (Avx2.IsSupported && rx1 - x >= 8)
            {
                Vector256<float> vDy = Vector256.Create(dy);
                Vector256<float> vDy2 = Avx.Multiply(vDy, vDy);
                Vector256<float> vDx = Avx.Add(Vector256.Create(x + 0.5f - cx), vLaneOffsets);
                int limit = rx1 - 8;

                for (; x <= limit; x += 8)
                {
                    Vector256<float> d2 = Avx.Add(Avx.Multiply(vDx, vDx), vDy2);
                    Vector256<float> scale = Avx.Add(vBaseScale, Avx.Multiply(d2, vInvR2Strength));
                    Vector256<float> sx = Avx.Max(
                        vZero,
                        Avx.Min(vXMax, Avx.Add(vCx, Avx.Multiply(vDx, scale)))
                    );
                    Vector256<float> sy = Avx.Max(
                        vZero,
                        Avx.Min(vYMax, Avx.Add(vCy, Avx.Multiply(vDy, scale)))
                    );

                    Vector256<int> ix = Avx.ConvertToVector256Int32WithTruncation(sx);
                    Vector256<int> iy = Avx.ConvertToVector256Int32WithTruncation(sy);
                    Avx2.Add(Avx2.MultiplyLow(iy, vWidth), ix).Store(offs);

                    for (int k = 0; k < 8; k++)
                    {
                        int off = offs[k];
                        dstURow[x + k] = srcU[off];
                        dstVRow[x + k] = srcV[off];
                    }

                    vDx = Avx.Add(vDx, vStep);
                }
            }

            for (; x < rx1; x++)
            {
                float dx = x + 0.5f - cx;
                float d2 = dx * dx + dy * dy;
                float scale = baseScale + d2 * invR2Strength;
                int ix = (int)Math.Clamp(cx + dx * scale, 0f, cXMax);
                int iy = (int)Math.Clamp(cy + dy * scale, 0f, cYMax);
                int off = iy * cWidth + ix;
                dstURow[x] = srcU[off];
                dstVRow[x] = srcV[off];
            }
        }
    }
}

/// <summary>
/// Draws what the tracker sees on the app's preview only, never on the camera feed: faces in
/// green, and hands in yellow while a gesture effect is looking for them.
/// </summary>
public sealed class TrackingOverlay(VisionTracker vision, FaceFollowEffect follow)
    : IPreviewOverlay,
        IVisionConsumer
{
    private volatile bool _enabled;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    // Hands are the costly search; they're drawn only when a gesture effect already asks for them.
    public VisionNeeds VisionNeeds => _enabled ? VisionNeeds.Faces : VisionNeeds.None;

    public void Draw(Span<byte> i420, in EffectFrameContext context)
    {
        VisionResult seen = vision.Latest;
        if (!seen.IsFreshFor(context))
            return;

        // Detections are in the frame before Face Follow cropped it.
        CropRect crop = follow.CurrentCrop;
        NormRect Map(NormRect r) =>
            new(
                (float)((r.X - crop.X) / crop.W),
                (float)((r.Y - crop.Y) / crop.H),
                (float)(r.W / crop.W),
                (float)(r.H / crop.H)
            );

        FrameDimensions dims = context.Dimensions;
        foreach (Face face in seen.Faces)
        {
            I420Drawing.DrawBox(i420, dims, Map(face.Box), I420Drawing.Color.Green);
            foreach (Vector2 p in (ReadOnlySpan<Vector2>)[face.LeftEye, face.RightEye, face.Nose])
                I420Drawing.DrawBox(
                    i420,
                    dims,
                    Map(new NormRect(p.X, p.Y, 0, 0)),
                    I420Drawing.Color.White,
                    8
                );
        }
        foreach (Hand hand in seen.Hands)
            I420Drawing.DrawBox(i420, dims, Map(hand.Box), I420Drawing.Color.Yellow);
    }
}

/// <summary>The face- and hand-tracking effects, which all share one tracker.</summary>
public sealed record VisionEffects(
    VisionTracker Tracker,
    FaceFollowEffect FaceFollow,
    BigHeadEffect BigHead,
    DealWithItEffect DealWithIt,
    TrackingOverlay Tracking,
    SlapDetector Slap
)
{
    public static VisionEffects Create(VisionTracker tracker)
    {
        var follow = new FaceFollowEffect(tracker);
        return new(tracker, follow, new(tracker), new(tracker), new(tracker, follow), new(tracker));
    }

    public IReadOnlyList<TuningGroup> Tuning =>
        [FaceFollow.Tuning, BigHead.Tuning, DealWithIt.Tuning, Slap.Tuning, Tracker.Tuning];
}
