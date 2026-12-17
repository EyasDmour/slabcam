using SlabCam.Effects;
using SlabCam.Models;

namespace SlabCam.Vision;

/// <summary>
/// Detects a slap: a fast sideways sweep of motion across the frame shortly after a hand was seen.
/// A real slap is too blurred for the palm detector, so the sweep is measured by frame differencing
/// on a tiny grayscale copy of every frame; the palm detector only arms it.
/// </summary>
public sealed partial class SlapDetector(VisionTracker vision)
    : IFrameAnalyzer,
        IVisionConsumer,
        ITunable
{
    private const int GridWidth = 64;

    private readonly TuningParameter _minTravel = new(
        "slap.minTravel",
        nameof(Labels.TuneMinTravel),
        0.1,
        0.95,
        0.4,
        "0%",
        common: true
    );
    private readonly TuningParameter _maxDuration = new(
        "slap.maxDuration",
        nameof(Labels.TuneMaxDuration),
        0.1,
        1,
        0.5,
        "0.00 s",
        common: true
    );
    private readonly TuningParameter _horizontal = new(
        "slap.horizontal",
        nameof(Labels.TuneHorizontalRatio),
        1,
        8,
        2.5,
        "0.0"
    );
    private readonly TuningParameter _minMotion = new(
        "slap.minMotion",
        nameof(Labels.TuneMinMotion),
        0.005,
        0.3,
        0.04,
        "0.000"
    );
    private readonly TuningParameter _maxMotion = new(
        "slap.maxMotion",
        nameof(Labels.TuneMaxMotion),
        0.1,
        0.95,
        0.45
    );
    private readonly TuningParameter _threshold = new(
        "slap.threshold",
        nameof(Labels.TunePixelThreshold),
        5,
        100,
        30,
        "0"
    );
    private readonly TuningParameter _handMemory = new(
        "slap.handMemory",
        nameof(Labels.TuneHandMemory),
        0,
        5,
        1.5,
        "0.0"
    );
    private readonly TuningParameter _headExclusion = new(
        "slap.headExclusion",
        nameof(Labels.TuneHeadExclusion),
        0,
        3,
        1.6,
        "0.0"
    );
    private readonly TuningParameter _cooldown = new(
        "slap.cooldown",
        nameof(Labels.TuneCooldown),
        0.2,
        5,
        1.5,
        "0.0"
    );

    private readonly List<(TimeSpan Time, float X, float Y)> _sweep = [];
    private byte[] _previous = [];
    private byte[] _current = [];
    private FrameDimensions _dims;
    private int _gridHeight;
    private bool _hasPrevious;
    private TimeSpan? _lastHandSeen;
    private TimeSpan _quietUntil;
    private TimeSpan _lastFrame;
    private volatile bool _enabled;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public VisionNeeds VisionNeeds =>
        _enabled ? VisionNeeds.Hands | VisionNeeds.Faces : VisionNeeds.None;

    public TuningGroup Tuning =>
        field ??= new(
            nameof(Labels.SlapToSpin),
            [
                _minTravel,
                _maxDuration,
                _horizontal,
                _minMotion,
                _maxMotion,
                _threshold,
                _handMemory,
                _headExclusion,
                _cooldown,
            ]
        );

    public event Action? Slapped;

    partial void TraceSweep(
        TimeSpan duration,
        float travelX,
        float travelY,
        float motion,
        bool handSeen,
        bool fired
    );

    public void Analyze(ReadOnlySpan<byte> i420, in EffectFrameContext context)
    {
        FrameDimensions dims = context.Dimensions;
        // Each stream session counts time from zero, so time going back means a new session:
        // the last one's frame, sweep, hand and cooldown don't carry over.
        if (dims != _dims || context.Timestamp < _lastFrame)
        {
            _dims = dims;
            _gridHeight = Math.Max(1, GridWidth * dims.Height / dims.Width);
            _previous = new byte[GridWidth * _gridHeight];
            _current = new byte[GridWidth * _gridHeight];
            _hasPrevious = false;
            _sweep.Clear();
            (_lastHandSeen, _quietUntil) = (null, TimeSpan.Zero);
        }
        _lastFrame = context.Timestamp;

        for (int gy = 0; gy < _gridHeight; gy++)
        {
            int row = (gy * dims.Height + dims.Height / 2) / _gridHeight * dims.Width;
            for (int gx = 0; gx < GridWidth; gx++)
                _current[gy * GridWidth + gx] = i420[
                    row + (gx * dims.Width + dims.Width / 2) / GridWidth
                ];
        }

        VisionResult seen = vision.Latest;
        if (seen.IsFreshFor(context) && seen.Hands.Count > 0)
            _lastHandSeen = seen.Timestamp;
        // Moving your head is not a slap: ignore motion around the face.
        NormRect? head =
            _headExclusion.Value > 0 ? seen.FaceFor(context)?.Box.Inflate(_headExclusion.F) : null;

        int moving = 0;
        float sumX = 0;
        float sumY = 0;
        int threshold = (int)_threshold.Value;
        if (_hasPrevious)
        {
            for (int gy = 0; gy < _gridHeight; gy++)
            {
                float y = (gy + 0.5f) / _gridHeight;
                for (int gx = 0; gx < GridWidth; gx++)
                {
                    int i = gy * GridWidth + gx;
                    float x = (gx + 0.5f) / GridWidth;
                    if (
                        Math.Abs(_current[i] - _previous[i]) > threshold
                        && head?.Contains(x, y) != true
                    )
                    {
                        moving++;
                        sumX += x;
                        sumY += y;
                    }
                }
            }
        }
        (_previous, _current) = (_current, _previous);
        _hasPrevious = true;

        float motion = (float)moving / (GridWidth * _gridHeight);
        if (motion < _minMotion.F || motion > _maxMotion.F)
        {
            EndSweep(context.Timestamp, motion, fired: false);
            return;
        }

        float cx = sumX / moving;
        float cy = sumY / moving;
        if (_sweep.Count > 0)
        {
            // The sweep must keep going one way; a reversal starts a new one.
            float direction = _sweep[^1].X - _sweep[0].X;
            float step = cx - _sweep[^1].X;
            if (
                Math.Abs(direction) > 0.02f
                && Math.Sign(step) != Math.Sign(direction)
                && Math.Abs(step) > 0.08f
            )
                _sweep.Clear();
        }
        _sweep.Add((context.Timestamp, cx, cy));
        TimeSpan window = TimeSpan.FromSeconds(_maxDuration.Value);
        while (_sweep.Count > 1 && context.Timestamp - _sweep[0].Time > window)
            _sweep.RemoveAt(0);

        float travelX = Math.Abs(cx - _sweep[0].X);
        float travelY = Math.Abs(cy - _sweep[0].Y);
        if (
            travelX >= _minTravel.F
            && travelX >= _horizontal.F * travelY
            && HandSeenRecently(context.Timestamp)
            && context.Timestamp >= _quietUntil
        )
        {
            _quietUntil = context.Timestamp + TimeSpan.FromSeconds(_cooldown.Value);
            EndSweep(context.Timestamp, motion, fired: true);
            Slapped?.Invoke();
        }
    }

    // A hand memory of zero means no hand is needed at all.
    private bool HandSeenRecently(TimeSpan now) =>
        _handMemory.Value <= 0
        || (_lastHandSeen is { } seen && (now - seen).TotalSeconds < _handMemory.Value);

    private void EndSweep(TimeSpan now, float motion, bool fired)
    {
        if (_sweep.Count >= 2)
        {
            TraceSweep(
                now - _sweep[0].Time,
                _sweep[^1].X - _sweep[0].X,
                _sweep[^1].Y - _sweep[0].Y,
                motion,
                HandSeenRecently(now),
                fired
            );
        }
        _sweep.Clear();
    }
}
