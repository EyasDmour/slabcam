namespace SlabCam.Streaming;

internal enum PacketVerdict
{
    /// <summary>Feed the packet to the decoder.</summary>
    Forward,

    /// <summary>Discard the packet; the decoder waits for the next keyframe.</summary>
    Drop,

    /// <summary>Discard the packet and ask the phone to restart its encoder with a keyframe.</summary>
    DropAndRequestKeyFrame,
}

/// <summary>
/// Keeps the virtual camera live instead of letting latency pile up. Delay is estimated from two
/// sources: the phone-to-PC queue (packet arrival time versus the camera's capture timestamp,
/// relative to the best offset seen so far) and the frames still queued inside the decoder. When
/// that delay stays above budget, packets are dropped until a fresh keyframe arrives, which the
/// phone is asked to produce immediately instead of waiting for its 10-second keyframe interval.
/// </summary>
internal sealed class LatencyGuard(
    double frameIntervalMs,
    double maxLagMs = 250.0,
    double sustainMs = 300.0,
    double hardLimitMs = 1000.0,
    double keyFrameRetryMs = 2000.0
)
{
    // The phone's and PC's clocks drift apart by tens of ppm; let the baseline creep upward at
    // 200 ppm so an hour-long session cannot accumulate phantom lag.
    private const double BaselineDriftPerMs = 0.0002;

    private double _baselineOffsetMs = double.PositiveInfinity;
    private double _baselineAtMs;
    private double? _overBudgetSinceMs;
    private double _lastKeyFrameRequestMs = double.NegativeInfinity;

    public bool IsCatchingUp { get; private set; }

    /// <summary>Estimated camera-to-decoder-output delay of the last evaluated packet.</summary>
    public double LastLagMs { get; private set; }

    /// <summary>Phone-to-PC queueing delay of the last evaluated packet.</summary>
    public double LastTransportLagMs { get; private set; }

    public PacketVerdict Evaluate(double nowMs, ulong ptsUs, bool isKeyFrame, long framesInFlight)
    {
        LastTransportLagMs = ptsUs > 0 ? MeasureTransportLag(nowMs, ptsUs / 1000.0) : 0.0;
        LastLagMs = LastTransportLagMs + Math.Max(0, framesInFlight) * frameIntervalMs;

        if (IsCatchingUp)
        {
            if (isKeyFrame && LastTransportLagMs <= maxLagMs)
            {
                IsCatchingUp = false;
                _overBudgetSinceMs = null;
                return PacketVerdict.Forward;
            }

            return RequestKeyFrameIfDue(nowMs);
        }

        if (LastLagMs <= maxLagMs)
        {
            _overBudgetSinceMs = null;
            return PacketVerdict.Forward;
        }

        _overBudgetSinceMs ??= nowMs;
        if (nowMs - _overBudgetSinceMs.Value < sustainMs && LastLagMs < hardLimitMs)
            return PacketVerdict.Forward;

        if (nowMs - _lastKeyFrameRequestMs < keyFrameRetryMs)
            return PacketVerdict.Forward;

        IsCatchingUp = true;
        _lastKeyFrameRequestMs = nowMs;
        return PacketVerdict.DropAndRequestKeyFrame;
    }

    private PacketVerdict RequestKeyFrameIfDue(double nowMs)
    {
        if (nowMs - _lastKeyFrameRequestMs < keyFrameRetryMs)
            return PacketVerdict.Drop;

        _lastKeyFrameRequestMs = nowMs;
        return PacketVerdict.DropAndRequestKeyFrame;
    }

    private double MeasureTransportLag(double arrivalMs, double captureMs)
    {
        double offset = arrivalMs - captureMs;
        if (double.IsPositiveInfinity(_baselineOffsetMs))
        {
            _baselineOffsetMs = offset;
            _baselineAtMs = arrivalMs;
            return 0.0;
        }

        double drifted = _baselineOffsetMs + (arrivalMs - _baselineAtMs) * BaselineDriftPerMs;
        _baselineOffsetMs = Math.Min(offset, drifted);
        _baselineAtMs = arrivalMs;
        return offset - _baselineOffsetMs;
    }
}
