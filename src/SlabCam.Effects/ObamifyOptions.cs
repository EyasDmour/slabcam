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

    public static ObamifyOptions Default { get; } = new();

    /// <summary>
    /// Matches Spu7Nix/obamify's resolution-normalized proximity scaling (<c>gui.rs</c>).
    /// </summary>
    public static long ScaleProximityForGrid(int gridSize, long baseProximityAt128 = 13) =>
        Math.Max(0L, (long)(baseProximityAt128 / (gridSize / 128.0)));
}
