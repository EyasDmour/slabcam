using SlabCam.Models;

namespace SlabCam.Effects;

public readonly record struct EffectFrameContext(FrameDimensions Dimensions, TimeSpan Timestamp);

public interface IVideoEffect
{
    string Id { get; }
    string DisplayName { get; }
    bool IsActive { get; }

    event Action<bool>? ActiveChanged;

    void Reset();

    /// <summary>
    /// Applies the effect to <paramref name="inputYuv420"/>, writing the result into
    /// <paramref name="outputYuv420"/>. Returns true when outputYuv420 was populated.
    /// </summary>
    bool TryApply(
        ReadOnlySpan<byte> inputYuv420,
        Span<byte> outputYuv420,
        in EffectFrameContext context
    );
}

public interface ITriggerableVideoEffect : IVideoEffect
{
    void Trigger();
}
