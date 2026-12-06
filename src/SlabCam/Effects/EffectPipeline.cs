using SlabCam.Models;
using SlabCam.Processing;

namespace SlabCam.Effects;

/// <summary>
/// Orchestrates base FrameProcessor transforms and zero-allocation modular IVideoEffect passes.
/// </summary>
public sealed class EffectPipeline
{
    private readonly IVideoEffect[] _effects;
    private readonly FrameProcessor _frameProcessor = new();
    private byte[] _baseBuffer = [];
    private byte[] _pingBuffer = [];
    private byte[] _pongBuffer = [];

    public EffectPipeline(IEnumerable<IVideoEffect> effects)
    {
        _effects = [.. effects];
        foreach (var effect in _effects)
            effect.ActiveChanged += _ => ActiveStateChanged?.Invoke(HasActiveEffect);
    }

    public IReadOnlyList<IVideoEffect> Effects => _effects;

    public bool HasActiveEffect
    {
        get
        {
            foreach (var effect in _effects)
            {
                if (effect.IsActive)
                    return true;
            }
            return false;
        }
    }

    public event Action<bool>? ActiveStateChanged;

    public void ResetAll()
    {
        foreach (var effect in _effects)
            effect.Reset();
    }

    public ReadOnlySpan<byte> ProcessFrame(
        ReadOnlySpan<byte> rawSrcYuv420,
        FrameDimensions dims,
        in FrameTransform transform,
        TimeSpan timestamp,
        out bool anyEffectApplied
    )
    {
        anyEffectApplied = false;
        int frameBytes = dims.Yuv420Length;
        EnsureBuffers(frameBytes);

        ReadOnlySpan<byte> current;
        if (transform.IsIdentity)
        {
            // Skip copying unless no effect ends up writing to output buffers (caller needs contiguous output)
            current = rawSrcYuv420[..frameBytes];
        }
        else
        {
            _frameProcessor.TransformYuv420(
                rawSrcYuv420,
                dims,
                _baseBuffer.AsSpan(0, frameBytes),
                dims,
                transform
            );
            current = _baseBuffer.AsSpan(0, frameBytes);
        }

        if (_effects.Length == 0)
            return current;

        var ctx = new EffectFrameContext(dims, timestamp);
        bool usePing = true;
        foreach (var effect in _effects)
        {
            Span<byte> target = usePing
                ? _pingBuffer.AsSpan(0, frameBytes)
                : _pongBuffer.AsSpan(0, frameBytes);

            if (effect.TryApply(current, target, in ctx))
            {
                current = target;
                usePing = !usePing;
                anyEffectApplied = true;
            }
        }

        return current;
    }

    private void EnsureBuffers(int frameBytes)
    {
        if (_baseBuffer.Length < frameBytes)
        {
            _baseBuffer = new byte[frameBytes];
            _pingBuffer = new byte[frameBytes];
            _pongBuffer = new byte[frameBytes];
        }
    }
}
