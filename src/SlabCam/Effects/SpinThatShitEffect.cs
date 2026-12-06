using SlabCam.Effects;

namespace SlabCam.Effects;

public sealed class SpinThatShitEffect(
    SpinOptions? options = null,
    TimeProvider? timeProvider = null,
    Random? random = null
) : ITriggerableVideoEffect
{
    private readonly SpinOptions _options = options ?? SpinOptions.Default;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Random _random = random ?? Random.Shared;
    private readonly object _gate = new();

    private bool _active;
    private long _startTimestamp;
    private double _axisX = 0.0;
    private double _axisY = 1.0;
    private double _axisZ = 0.0;

    public string Id => "spin-that-shit";
    public string DisplayName => "Spin That Shit";

    public bool IsActive
    {
        get
        {
            lock (_gate)
                return _active;
        }
    }

    public event Action<bool>? ActiveChanged;

    public void Trigger()
    {
        lock (_gate)
        {
            if (_active)
                return;

            (_axisX, _axisY, _axisZ) = SpinMath.PickRandomTumbleAxis(_random, _options.MaxAxisZ);
            _startTimestamp = _timeProvider.GetTimestamp();
            _active = true;
        }

        ActiveChanged?.Invoke(true);
    }

    public void Reset()
    {
        bool changed;
        lock (_gate)
        {
            changed = _active;
            _active = false;
        }

        if (changed)
            ActiveChanged?.Invoke(false);
    }

    public bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    )
    {
        double progress;
        double ax,
            ay,
            az;

        lock (_gate)
        {
            if (!_active)
                return false;

            double elapsedMs = _timeProvider.GetElapsedTime(_startTimestamp).TotalMilliseconds;
            double totalMs = Math.Max(1.0, _options.Duration.TotalMilliseconds);
            progress = elapsedMs / totalMs;
            if (progress >= 1.0)
            {
                _active = false;
                ax = ay = az = 0.0;
                progress = 1.0;
            }
            else
            {
                ax = _axisX;
                ay = _axisY;
                az = _axisZ;
            }
        }

        if (progress >= 1.0)
        {
            ActiveChanged?.Invoke(false);
            return false;
        }

        SpinMath.RenderSpinYuv420(
            inputYuv420,
            outputYuv420,
            context.Dimensions,
            progress,
            ax,
            ay,
            az,
            _options
        );
        return true;
    }
}
