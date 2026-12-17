using SlabCam.Models;
using SlabCam.Processing;
using SlabCam.Vision;

namespace SlabCam.Effects;

/// <summary>
/// Orchestrates base FrameProcessor transforms and zero-allocation modular IVideoEffect passes.
/// </summary>
public sealed class EffectPipeline
{
    private readonly IVideoEffect[] _effects;
    private readonly IFrameAnalyzer[] _analyzers;
    private readonly IVisionConsumer[] _visionConsumers;
    private readonly IPreviewOverlay[] _overlays;
    private readonly VisionTracker? _vision;
    private readonly FrameProcessor _frameProcessor = new();
    private byte[] _baseBuffer = [];
    private byte[] _pingBuffer = [];
    private byte[] _pongBuffer = [];

    public EffectPipeline(
        IEnumerable<IVideoEffect> effects,
        IEnumerable<IFrameAnalyzer>? analyzers = null,
        VisionTracker? vision = null,
        IEnumerable<IPreviewOverlay>? overlays = null
    )
    {
        _effects = [.. effects];
        _analyzers = [.. analyzers ?? []];
        _overlays = [.. overlays ?? []];
        _visionConsumers =
        [
            .. _effects.OfType<IVisionConsumer>(),
            .. _analyzers.OfType<IVisionConsumer>(),
            .. _overlays.OfType<IVisionConsumer>(),
        ];
        _vision = vision;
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

        // An effect that moves the crop gets the whole frame, plus the crop to move.
        CropRect? handedCrop = null;
        FrameTransform baseTransform = transform;
        if (!transform.Crop.IsFullFrame && TakesCrop())
        {
            handedCrop = transform.Crop;
            baseTransform = transform with { Crop = CropRect.FullFrame };
        }

        ReadOnlySpan<byte> current;
        if (baseTransform.IsIdentity)
        {
            // Skip copying unless an effect writes into a separate output buffer.
            current = rawSrcYuv420[..frameBytes];
        }
        else
        {
            if (_baseBuffer.Length < frameBytes)
                _baseBuffer = new byte[frameBytes];
            _frameProcessor.TransformYuv420(
                rawSrcYuv420,
                dims,
                _baseBuffer.AsSpan(0, frameBytes),
                dims,
                baseTransform
            );
            current = _baseBuffer.AsSpan(0, frameBytes);
        }

        var ctx = new EffectFrameContext(dims, timestamp, handedCrop);
        Analyze(current, in ctx);
        if (_effects.Length == 0)
            return current;

        bool usePing = true;
        foreach (var effect in _effects)
        {
            if (!effect.IsActive)
                continue;

            byte[] targetBuffer = usePing
                ? (
                    _pingBuffer.Length < frameBytes
                        ? _pingBuffer = new byte[frameBytes]
                        : _pingBuffer
                )
                : (
                    _pongBuffer.Length < frameBytes
                        ? _pongBuffer = new byte[frameBytes]
                        : _pongBuffer
                );
            Span<byte> target = targetBuffer.AsSpan(0, frameBytes);

            if (effect.TryApply(current, target, in ctx))
            {
                current = target;
                usePing = !usePing;
                anyEffectApplied = true;
            }
        }

        return current;
    }

    private bool TakesCrop()
    {
        foreach (IVideoEffect effect in _effects)
        {
            if (effect.TakesCrop)
                return true;
        }
        return false;
    }

    /// <summary>True when the preview must show the processed frame so overlays line up.</summary>
    public bool HasPreviewOverlay
    {
        get
        {
            foreach (var overlay in _overlays)
            {
                if (overlay.Enabled)
                    return true;
            }
            return false;
        }
    }

    public void DrawPreviewOverlays(
        Span<byte> previewYuv420,
        FrameDimensions dims,
        TimeSpan timestamp
    )
    {
        var ctx = new EffectFrameContext(dims, timestamp);
        foreach (var overlay in _overlays)
        {
            if (overlay.Enabled)
                overlay.Draw(previewYuv420, in ctx);
        }
    }

    private void Analyze(ReadOnlySpan<byte> frame, in EffectFrameContext ctx)
    {
        VisionNeeds needs = VisionNeeds.None;
        foreach (var consumer in _visionConsumers)
            needs |= consumer.VisionNeeds;
        if (needs != VisionNeeds.None)
            _vision?.Submit(frame, ctx.Dimensions, ctx.Timestamp, needs);

        foreach (var analyzer in _analyzers)
        {
            if (analyzer.Enabled)
                analyzer.Analyze(frame, in ctx);
        }
    }
}
