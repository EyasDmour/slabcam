// Adapted from Spu7Nix/obamify (MIT License, Copyright (c) 2025 Spu7Nix)
// https://github.com/Spu7Nix/obamify

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;

namespace SlabCam.Effects;

/// <summary>
/// Resampled target portrait RGB values and per-pixel facial feature weights.
/// </summary>
public sealed record ObamifyTarget(int Size, byte[] Rgb, int[] Weights);

/// <summary>
/// Loads and caches the embedded Obama target portrait and weight map.
/// </summary>
public static class ObamifyAssets
{
    private const int BaseSize = 256;
    private static readonly Lazy<RawTarget> s_raw = new(LoadEmbeddedTarget);
    private static readonly ConcurrentDictionary<int, ObamifyTarget> s_cache = new();

    private sealed record RawTarget(int Size, byte[] Rgb, byte[] Weights);

    public static ObamifyTarget GetTarget(int gridSize)
    {
        if (gridSize is < 16 or > BaseSize)
            throw new ArgumentOutOfRangeException(
                nameof(gridSize),
                gridSize,
                $"GridSize must be between 16 and {BaseSize}."
            );

        return s_cache.GetOrAdd(gridSize, static n => BuildTarget(s_raw.Value, n));
    }

    public static ObamifyTarget CreateCustomTarget(int size, byte[] rgb, int[]? weights = null)
    {
        if (size is < 16 or > BaseSize)
            throw new ArgumentOutOfRangeException(
                nameof(size),
                size,
                $"GridSize must be between 16 and {BaseSize}."
            );
        int count = size * size;
        if (rgb.Length != count * 3)
            throw new ArgumentException($"Expected {count * 3} RGB bytes.", nameof(rgb));

        int[] resolvedWeights;
        if (weights is not null)
        {
            if (weights.Length != count)
                throw new ArgumentException($"Expected {count} weight entries.", nameof(weights));
            resolvedWeights = [.. weights];
        }
        else
        {
            resolvedWeights = new int[count];
            Array.Fill(resolvedWeights, 255);
        }

        return new ObamifyTarget(size, [.. rgb], resolvedWeights);
    }

    private static RawTarget LoadEmbeddedTarget()
    {
        Assembly asm = typeof(ObamifyAssets).Assembly;
        string? resourceName = asm.GetManifestResourceNames()
            .FirstOrDefault(static n =>
                n.EndsWith("obama256.dat.zst", StringComparison.OrdinalIgnoreCase)
            );
        if (resourceName is null)
            throw new InvalidOperationException(
                "Missing embedded Obamify target resource (obama256.dat.zst)."
            );

        using Stream compressed = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Unable to open embedded resource '{resourceName}'."
            );
        using var zstd = new ZstandardStream(compressed, CompressionMode.Decompress);
        using var ms = new MemoryStream(6 + BaseSize * BaseSize * 4);
        zstd.CopyTo(ms);
        byte[] raw = ms.ToArray();

        if (raw.Length < 6 || !raw.AsSpan(0, 4).SequenceEqual("OBM1"u8))
            throw new InvalidDataException("Invalid Obamify target asset header.");

        int size = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4, 2));
        if (size != BaseSize)
            throw new InvalidDataException(
                $"Unexpected Obamify target dimension {size}; expected {BaseSize}."
            );

        int rgbLen = size * size * 3;
        int weightsLen = size * size;
        if (raw.Length != 6 + rgbLen + weightsLen)
            throw new InvalidDataException(
                $"Corrupt Obamify target payload length ({raw.Length} bytes)."
            );

        byte[] rgb = new byte[rgbLen];
        byte[] weights = new byte[weightsLen];
        Buffer.BlockCopy(raw, 6, rgb, 0, rgbLen);
        Buffer.BlockCopy(raw, 6 + rgbLen, weights, 0, weightsLen);
        return new RawTarget(size, rgb, weights);
    }

    private static ObamifyTarget BuildTarget(RawTarget raw, int gridSize)
    {
        int count = gridSize * gridSize;
        byte[] rgb = new byte[count * 3];
        int[] weights = new int[count];

        if (gridSize == raw.Size)
        {
            Buffer.BlockCopy(raw.Rgb, 0, rgb, 0, rgb.Length);
            for (int i = 0; i < count; i++)
                weights[i] = raw.Weights[i];
            return new ObamifyTarget(gridSize, rgb, weights);
        }

        // Box-average / bilinear area downsample from 256x256 to gridSize x gridSize.
        double scale = (double)raw.Size / gridSize;
        for (int dy = 0; dy < gridSize; dy++)
        {
            double sy0 = dy * scale;
            double sy1 = (dy + 1) * scale;
            int iy0 = Math.Clamp((int)Math.Floor(sy0), 0, raw.Size - 1);
            int iy1 = Math.Clamp((int)Math.Ceiling(sy1) - 1, iy0, raw.Size - 1);

            for (int dx = 0; dx < gridSize; dx++)
            {
                double sx0 = dx * scale;
                double sx1 = (dx + 1) * scale;
                int ix0 = Math.Clamp((int)Math.Floor(sx0), 0, raw.Size - 1);
                int ix1 = Math.Clamp((int)Math.Ceiling(sx1) - 1, ix0, raw.Size - 1);

                double sumR = 0,
                    sumG = 0,
                    sumB = 0,
                    sumW = 0,
                    totalArea = 0;
                for (int sy = iy0; sy <= iy1; sy++)
                {
                    double wy = Math.Min(sy + 1.0, sy1) - Math.Max(sy, sy0);
                    if (wy <= 0.0)
                        continue;

                    int rowOffset = sy * raw.Size;
                    for (int sx = ix0; sx <= ix1; sx++)
                    {
                        double wx = Math.Min(sx + 1.0, sx1) - Math.Max(sx, sx0);
                        if (wx <= 0.0)
                            continue;

                        double area = wx * wy;
                        int idx = rowOffset + sx;
                        int rgbIdx = idx * 3;
                        sumR += raw.Rgb[rgbIdx] * area;
                        sumG += raw.Rgb[rgbIdx + 1] * area;
                        sumB += raw.Rgb[rgbIdx + 2] * area;
                        sumW += raw.Weights[idx] * area;
                        totalArea += area;
                    }
                }

                double inv = totalArea > 0.0 ? 1.0 / totalArea : 1.0;
                int dstIdx = dy * gridSize + dx;
                int dstRgb = dstIdx * 3;
                rgb[dstRgb] = (byte)Math.Clamp((int)Math.Round(sumR * inv), 0, 255);
                rgb[dstRgb + 1] = (byte)Math.Clamp((int)Math.Round(sumG * inv), 0, 255);
                rgb[dstRgb + 2] = (byte)Math.Clamp((int)Math.Round(sumB * inv), 0, 255);
                weights[dstIdx] = Math.Clamp((int)Math.Round(sumW * inv), 0, 255);
            }
        }

        return new ObamifyTarget(gridSize, rgb, weights);
    }
}
