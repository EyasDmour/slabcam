using System.Numerics;
using SlabCam.Effects;
using SlabCam.Models;

namespace SlabCam.Vision;

/// <summary>A rectangle in normalized frame coordinates (0..1 on both axes).</summary>
public readonly record struct NormRect(float X, float Y, float W, float H)
{
    public Vector2 Center => new(X + W / 2, Y + H / 2);

    public float Area => W * H;

    public float IntersectionOverUnion(NormRect other)
    {
        float iw = MathF.Min(X + W, other.X + other.W) - MathF.Max(X, other.X);
        float ih = MathF.Min(Y + H, other.Y + other.H) - MathF.Max(Y, other.Y);
        if (iw <= 0 || ih <= 0)
            return 0;
        float inter = iw * ih;
        return inter / (Area + other.Area - inter);
    }

    public NormRect Inflate(float factor) =>
        new(X - W * (factor - 1) / 2, Y - H * (factor - 1) / 2, W * factor, H * factor);

    public bool Contains(float x, float y) => x >= X && x < X + W && y >= Y && y < Y + H;
}

/// <summary>A detected face. Eyes are as they appear in the image (left = smaller x).</summary>
public sealed record Face(
    NormRect Box,
    Vector2 LeftEye,
    Vector2 RightEye,
    Vector2 Nose,
    float Score
);

/// <summary>A detected palm (MediaPipe palm boxes cover the palm, not the fingers).</summary>
public sealed record Hand(NormRect Box, float Score);

public sealed record VisionResult(
    TimeSpan Timestamp,
    FrameDimensions Dimensions,
    IReadOnlyList<Face> Faces,
    IReadOnlyList<Hand> Hands
)
{
    public static VisionResult Empty { get; } = new(TimeSpan.Zero, default, [], []);

    /// <summary>
    /// The largest face, if this result is recent enough to describe <paramref name="context"/>'s frame.
    /// </summary>
    public Face? FaceFor(in EffectFrameContext context) =>
        IsFreshFor(context) && Faces.Count > 0 ? Faces[0] : null;

    public bool IsFreshFor(in EffectFrameContext context) =>
        Dimensions == context.Dimensions
        && Timestamp <= context.Timestamp
        && context.Timestamp - Timestamp < VisionTracker.MaxResultAge;
}

[Flags]
public enum VisionNeeds
{
    None = 0,
    Faces = 1,
    Hands = 2,
}

/// <summary>Effects and analyzers that need the tracker running while they are on.</summary>
public interface IVisionConsumer
{
    VisionNeeds VisionNeeds { get; }
}
