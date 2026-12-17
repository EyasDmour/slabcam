using System.Numerics;
using SlabCam.Models;
using SlabCam.Vision;

namespace SlabCam.Effects;

/// <summary>
/// Pixel sunglasses drop from the top of the frame onto your eyes and stay until switched off,
/// when they go back up the way they came. Switching off mid-drop reverses them from where they are.
/// </summary>
public sealed class DealWithItEffect(VisionTracker vision)
    : ITriggerableVideoEffect,
        IVisionConsumer,
        ITunable
{
    internal static readonly string[] Glasses =
    [
        "##############################",
        "##############################",
        ".###WW#######....###WW#######.",
        ".##WW########....##WW########.",
        "..##########......##########..",
        "...########........########...",
    ];

    // Midpoint between the lens centres, and the distance between them, in sprite pixels.
    private const float AnchorX = 15f;
    private const float AnchorY = 4f;
    private const float LensSpacing = 16f;
    private static readonly TimeSpan FaceWait = TimeSpan.FromSeconds(1.5);

    private readonly TuningParameter _dropTime = new(
        "dealWithIt.drop",
        nameof(Labels.TuneDropTime),
        0.1,
        3,
        0.9
    );
    private readonly TuningParameter _liftTime = new(
        "dealWithIt.lift",
        nameof(Labels.TuneLiftTime),
        0.1,
        3,
        0.5
    );
    private readonly TuningParameter _size = new(
        "dealWithIt.size",
        nameof(Labels.TuneGlassesSize),
        0.5,
        3,
        1.5,
        "0.00×",
        common: true
    );
    private readonly TuningParameter _height = new(
        "dealWithIt.height",
        nameof(Labels.TuneGlassesHeight),
        -1,
        1,
        0.1,
        common: true
    );
    private readonly TuningParameter _smoothing = new(
        "dealWithIt.smoothing",
        nameof(Labels.TuneSmoothing),
        0.01,
        0.5,
        0.08
    );

    private readonly Lock _gate = new();
    private bool _on;
    private bool _visible;
    private double _progress;
    private bool _hasEyes;
    private TimeSpan? _waitingSince;
    private Vector2 _left;
    private Vector2 _right;
    private TimeSpan? _last;

    public string Id => "deal-with-it";
    public string DisplayName => "Deal With It";

    public TuningGroup Tuning =>
        field ??= new(
            nameof(Labels.DealWithIt),
            [_dropTime, _liftTime, _size, _height, _smoothing]
        );

    /// <summary>True while the glasses are wanted or still on screen.</summary>
    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _on || _visible;
        }
    }

    /// <summary>Whether the user has the glasses switched on.</summary>
    public bool IsOn
    {
        get
        {
            lock (_gate)
                return _on;
        }
    }

    public VisionNeeds VisionNeeds => IsOn ? VisionNeeds.Faces : VisionNeeds.None;

    /// <summary>Reports <see cref="IsOn"/> changes.</summary>
    public event Action<bool>? ActiveChanged;

    /// <summary>Switches the glasses on or off.</summary>
    public void Trigger()
    {
        bool on;
        lock (_gate)
        {
            _on = !_on;
            _waitingSince = null;
            on = _on;
        }
        ActiveChanged?.Invoke(on);
    }

    public void Reset()
    {
        bool wasOn;
        lock (_gate)
        {
            wasOn = _on;
            (_on, _visible, _progress, _hasEyes, _last) = (false, false, 0, false, null);
        }
        if (wasOn)
            ActiveChanged?.Invoke(false);
    }

    public bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    )
    {
        TimeSpan now = context.Timestamp;
        FrameDimensions dims = context.Dimensions;
        Face? face = vision.Latest.FaceFor(context);
        bool gaveUp = false;
        double progress;
        lock (_gate)
        {
            if (!_on && !_visible)
            {
                _last = null;
                return false;
            }

            TimeSpan elapsed = _last is { } last ? now - last : TimeSpan.Zero;
            _last = now;

            if (face is not null)
            {
                Vector2 size = new(dims.Width, dims.Height);
                float a = _hasEyes ? ToggleVideoEffect.Ease(elapsed, _smoothing.Value) : 1;
                _left += (face.LeftEye * size - _left) * a;
                _right += (face.RightEye * size - _right) * a;
                _hasEyes = true;
            }

            if (_on && !_hasEyes)
            {
                // The tracker only starts when switched on; give up if no face turns up.
                _waitingSince ??= now;
                if (now - _waitingSince > FaceWait)
                {
                    _on = false;
                    gaveUp = true;
                }
                progress = 0;
            }
            else
            {
                double step = Math.Clamp(elapsed.TotalSeconds, 0, 0.25);
                _progress = _on
                    ? Math.Min(1, _progress + step / _dropTime.Value)
                    : Math.Max(0, _progress - step / _liftTime.Value);
                progress = _progress;
            }
            _visible = progress > 0;
        }

        if (gaveUp)
            ActiveChanged?.Invoke(false);
        if (progress <= 0)
            return false;

        // Lifting retraces the drop backwards, bounce included.
        Vector2 eyes = (_left + _right) / 2;
        Vector2 line = _right - _left;
        float pixel = line.Length() / LensSpacing * _size.F;
        float rest = eyes.Y + _height.F * line.Length();
        float above = rest + Glasses.Length * pixel * 2;
        float y = rest - above * (1 - EaseOutBounce((float)progress));

        inputYuv420[..dims.Yuv420Length].CopyTo(outputYuv420);
        I420Drawing.DrawSprite(
            outputYuv420,
            dims,
            Glasses,
            AnchorX,
            AnchorY,
            eyes.X,
            y,
            pixel,
            MathF.Atan2(line.Y, line.X)
        );
        return true;
    }

    private static float EaseOutBounce(float x) =>
        x < 0.6f ? x * x / 0.36f
        : x < 0.85f ? 1 - 0.08f * MathF.Sin((x - 0.6f) / 0.25f * MathF.PI)
        : 1;
}
