// Adapted from Spu7Nix/obamify (MIT License, Copyright (c) 2025 Spu7Nix)
// https://github.com/Spu7Nix/obamify

namespace SlabCam.Effects;

/// <summary>
/// Configuration parameters for the genetic pixel-assignment solver and fluid particle morph.
/// </summary>
public sealed record ObamifyOptions
{
    public int GridSize { get; init; } = 128;
    public long ProximityImportance { get; init; } = 13;
    public int SwapsPerPixelPerGen { get; init; } = 128;
    public double CoolingRate { get; init; } = 0.97;
    public int MaxGenerations { get; init; } = 400;
    public float DestinationForce { get; init; } = 0.13f;
    public float PersonalSpace { get; init; } = 0.95f;
    public float AlignmentFactor { get; init; } = 0.8f;
    public float MaxVelocity { get; init; } = 5.5f;
    public int SnapStartAge { get; init; } = 175;
    public int SettleAge { get; init; } = 210;
    public ulong Seed { get; init; } = 12345UL;

    /// <summary>Multiplier applied to ProximityImportance at 0% strength (subtle, frame-preserving).</summary>
    public double SubtleProximityMultiplier { get; init; } = 6.0;

    public static ObamifyOptions Default { get; } = new();

    /// <summary>
    /// Maps Obama strength (0 = subtle / keeps original frame layout, 1 = full Obama) to ProximityImportance.
    /// Strength 1 returns ProximityImportance exactly; strength 0 returns ProximityImportance * SubtleProximityMultiplier.
    /// </summary>
    public long ProximityForStrength(double strength)
    {
        double s = double.IsFinite(strength) ? Math.Clamp(strength, 0.0, 1.0) : 1.0;
        double scaled =
            ProximityImportance * Math.Pow(Math.Max(1.0, SubtleProximityMultiplier), 1.0 - s);
        return Math.Max(0L, (long)Math.Round(scaled));
    }

    /// <summary>
    /// Matches Spu7Nix/obamify's resolution-normalized proximity scaling (<c>gui.rs</c>).
    /// </summary>
    public static long ScaleProximityForGrid(int gridSize, long baseProximityAt128 = 13) =>
        Math.Max(0L, (long)(baseProximityAt128 / (gridSize / 128.0)));
}
