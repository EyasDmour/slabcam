using SlabCam.Models;

namespace SlabCam.Effects;

/// <param name="UserCrop">
/// The user's crop, when an effect has <see cref="IVideoEffect.TakesCrop">taken it over</see>:
/// the frame then arrives uncropped, and that effect applies the crop.
/// </param>
public readonly record struct EffectFrameContext(
    FrameDimensions Dimensions,
    TimeSpan Timestamp,
    CropRect? UserCrop = null
);

public interface IVideoEffect
{
    string Id { get; }
    string DisplayName { get; }
    bool IsActive { get; }

    /// <summary>True when the effect crops the frame itself, in place of the user's crop.</summary>
    bool TakesCrop => false;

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

/// <summary>Draws on the app's preview only; the camera feed never shows it.</summary>
public interface IPreviewOverlay
{
    bool Enabled { get; }

    void Draw(Span<byte> previewYuv420, in EffectFrameContext context);
}

/// <summary>Watches frames without changing them, e.g. to detect gestures.</summary>
public interface IFrameAnalyzer
{
    bool Enabled { get; }

    void Analyze(ReadOnlySpan<byte> inputYuv420, in EffectFrameContext context);
}
