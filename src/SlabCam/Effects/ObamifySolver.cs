// Adapted from Spu7Nix/obamify (MIT License, Copyright (c) 2025 Spu7Nix)
// https://github.com/Spu7Nix/obamify

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SlabCam.Models;

namespace SlabCam.Effects;

/// <summary>
/// Ports Spu7Nix/obamify's genetic pixel-swapper assignment solver and fast YUV420p grid sampler.
/// </summary>
public static class ObamifySolver
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Cell16
    {
        public long H;
        public ushort SrcX;
        public ushort SrcY;
        public byte R;
        public byte G;
        public byte B;
        public byte Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Target8
    {
        public int Weight;
        public byte R;
        public byte G;
        public byte B;
        public byte Pad;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Heuristic(
        int srcX,
        int srcY,
        int dstX,
        int dstY,
        byte sr,
        byte sg,
        byte sb,
        byte tr,
        byte tg,
        byte tb,
        int colorWeight,
        long proximityImportance
    )
    {
        long dx = srcX - dstX;
        long dy = srcY - dstY;
        long spatial = dx * dx + dy * dy;
        long dr = sr - tr;
        long dg = sg - tg;
        long db = sb - tb;
        long color = dr * dr + dg * dg + db * db;
        long prox = spatial * proximityImportance;
        return color * colorWeight + prox * prox;
    }

    /// <summary>
    /// Samples an <paramref name="gridSize"/>x<paramref name="gridSize"/> grid across the entire
    /// <paramref name="dims"/> YUV420p frame (preserving limited-range BT.601 YUV values for splatting
    /// and RGB values for matching).
    /// </summary>
    public static void SampleYuv420Grid(
        ReadOnlySpan<byte> yuv420,
        FrameDimensions dims,
        int gridSize,
        out byte[] sourceRgb,
        out byte[] sourceYuv
    )
    {
        int w = dims.Width;
        int h = dims.Height;
        int cw = dims.ChromaWidth;
        int yPlaneLen = dims.YPlaneLength;
        int chromaPlaneLen = dims.ChromaPlaneLength;

        ReadOnlySpan<byte> yPlane = yuv420[..yPlaneLen];
        ReadOnlySpan<byte> uPlane = yuv420.Slice(yPlaneLen, chromaPlaneLen);
        ReadOnlySpan<byte> vPlane = yuv420.Slice(yPlaneLen + chromaPlaneLen, chromaPlaneLen);

        int count = gridSize * gridSize;
        sourceRgb = new byte[count * 3];
        sourceYuv = new byte[count * 3];

        for (int gy = 0; gy < gridSize; gy++)
        {
            int y0 = gy * h / gridSize;
            int y1 = Math.Max(y0 + 1, (gy + 1) * h / gridSize);
            int yStep = Math.Max(1, (y1 - y0) / 4);

            for (int gx = 0; gx < gridSize; gx++)
            {
                int x0 = gx * w / gridSize;
                int x1 = Math.Max(x0 + 1, (gx + 1) * w / gridSize);
                int xStep = Math.Max(1, (x1 - x0) / 4);

                int sumY = 0;
                int sumU = 0;
                int sumV = 0;
                int samples = 0;

                for (int sy = y0; sy < y1; sy += yStep)
                {
                    int yRow = sy * w;
                    int cRow = (sy >> 1) * cw;
                    for (int sx = x0; sx < x1; sx += xStep)
                    {
                        int cIdx = cRow + (sx >> 1);
                        sumY += yPlane[yRow + sx];
                        sumU += uPlane[cIdx];
                        sumV += vPlane[cIdx];
                        samples++;
                    }
                }

                byte avgY = (byte)(sumY / samples);
                byte avgU = (byte)(sumU / samples);
                byte avgV = (byte)(sumV / samples);

                // BT.601 limited-range YUV -> full-range RGB.
                int c = avgY - 16;
                int d = avgU - 128;
                int e = avgV - 128;
                int r = (298 * c + 409 * e + 128) >> 8;
                int g = (298 * c - 100 * d - 208 * e + 128) >> 8;
                int b = (298 * c + 516 * d + 128) >> 8;

                int idx = (gy * gridSize + gx) * 3;
                sourceYuv[idx] = avgY;
                sourceYuv[idx + 1] = avgU;
                sourceYuv[idx + 2] = avgV;

                sourceRgb[idx] = (byte)Math.Clamp(r, 0, 255);
                sourceRgb[idx + 1] = (byte)Math.Clamp(g, 0, 255);
                sourceRgb[idx + 2] = (byte)Math.Clamp(b, 0, 255);
            }
        }
    }

    /// <summary>
    /// Computes target->source pixel assignments using Spu7Nix's comparative swap-and-check heuristic.
    /// Parallelizes across disjoint 2D checkerboard tiles with shifted phases for power-of-two grids.
    /// Returns an array where <c>assignments[targetIdx] == sourceIdx</c>.
    /// </summary>
    public static unsafe int[] SolveGenetic(
        ReadOnlySpan<byte> sourceRgb,
        ObamifyTarget target,
        ObamifyOptions options,
        CancellationToken ct = default
    )
    {
        int n = target.Size;
        int cellCount = n * n;
        if (sourceRgb.Length < cellCount * 3)
            throw new ArgumentException(
                $"Expected at least {cellCount * 3} RGB bytes.",
                nameof(sourceRgb)
            );

        byte[] targetRgb = target.Rgb;
        int[] weights = target.Weights;
        long prox = options.ProximityImportance;

        var cells = new Cell16[cellCount];
        var targets = new Target8[cellCount];
        for (int i = 0; i < cellCount; i++)
        {
            int x = i % n;
            int y = i / n;
            int rgbIdx = i * 3;
            byte sr = sourceRgb[rgbIdx];
            byte sg = sourceRgb[rgbIdx + 1];
            byte sb = sourceRgb[rgbIdx + 2];
            byte tr = targetRgb[rgbIdx];
            byte tg = targetRgb[rgbIdx + 1];
            byte tb = targetRgb[rgbIdx + 2];
            int w = weights[i];

            targets[i] = new Target8
            {
                Weight = w,
                R = tr,
                G = tg,
                B = tb,
            };
            cells[i] = new Cell16
            {
                H = Heuristic(x, y, x, y, sr, sg, sb, tr, tg, tb, w, prox),
                SrcX = (ushort)x,
                SrcY = (ushort)y,
                R = sr,
                G = sg,
                B = sb,
            };
        }

        ulong baseSeed = options.Seed == 0 ? 0x9E3779B97F4A7C15UL : options.Seed;
        ulong seqRng = baseSeed;
        int swapsPerPx = Math.Max(1, options.SwapsPerPixelPerGen);
        int swapsPerGeneration = swapsPerPx * cellCount;
        bool canParallelizePow2 = n >= 64 && BitOperations.IsPow2((uint)n);
        int shift = canParallelizePow2 ? BitOperations.Log2((uint)n) : 0;
        int mask = n - 1;

        // Exact spatial cutoff above which proximity cost outweighs maximum possible RGB weight gain.
        int maxDist =
            prox <= 0 ? n : Math.Clamp((int)Math.Ceiling(Math.Sqrt(7053.0 / prox) * 1.7), 16, n);

        fixed (Cell16* pCells = cells)
        fixed (Target8* pTargets = targets)
        {
            Cell16* cellsPtr = pCells;
            Target8* targetsPtr = pTargets;

            for (int gen = 0; gen < options.MaxGenerations; gen++)
            {
                ct.ThrowIfCancellationRequested();
                int swapsMade = 0;
                uint span = (uint)(maxDist * 2 + 1);

                if (canParallelizePow2 && maxDist < n / 2)
                {
                    int tile = 16;
                    while (tile < maxDist * 2 && tile < n / 2)
                        tile <<= 1;

                    int half = tile >> 1;
                    int tilesPerAxis = n / tile;
                    int swapsPerTilePhase = Math.Max(1, (swapsPerPx * tile * tile) / 4);
                    int totalTiles = tilesPerAxis * tilesPerAxis;
                    var parallelOpts = new ParallelOptions { CancellationToken = ct };

                    for (int phase = 0; phase < 4; phase++)
                    {
                        int ox = (phase & 1) != 0 ? half : 0;
                        int oy = (phase & 2) != 0 ? half : 0;
                        int md = maxDist;
                        int g = gen;
                        int ph = phase;

                        Parallel.For(
                            0,
                            totalTiles,
                            parallelOpts,
                            () => 0,
                            (tIdx, _, localSwaps) =>
                            {
                                int tx = (tIdx % tilesPerAxis) * tile + ox;
                                int ty = (tIdx / tilesPerAxis) * tile + oy;
                                int x0 = tx;
                                int x1 = Math.Min(n, tx + tile);
                                int y0 = ty;
                                int y1 = Math.Min(n, ty + tile);
                                int tw = x1 - x0;
                                int th = y1 - y0;
                                if (tw <= 1 && th <= 1)
                                    return localSwaps;

                                ulong trng =
                                    baseSeed
                                    ^ ((ulong)(g * 4 + ph + 1) << 32)
                                    ^ ((ulong)(tIdx + 1) * 0xBF58476D1CE4E5B9UL);
                                for (int s = 0; s < swapsPerTilePhase; s++)
                                {
                                    ulong r = WyRand(ref trng);
                                    int ax = x0 + (int)(((r & 0xFFFFUL) * (ulong)tw) >> 16);
                                    int ay = y0 + (int)((((r >> 16) & 0xFFFFUL) * (ulong)th) >> 16);

                                    int bx = ax + (int)((((r >> 32) & 0xFFFFUL) * span) >> 16) - md;
                                    if (bx < x0)
                                        bx = x0;
                                    else if (bx >= x1)
                                        bx = x1 - 1;

                                    int by = ay + (int)((((r >> 48) & 0xFFFFUL) * span) >> 16) - md;
                                    if (by < y0)
                                        by = y0;
                                    else if (by >= y1)
                                        by = y1 - 1;

                                    int apos = (ay << shift) | ax;
                                    int bpos = (by << shift) | bx;
                                    if (apos == bpos)
                                        continue;

                                    Cell16 ca = cellsPtr[apos];
                                    Cell16 cb = cellsPtr[bpos];
                                    Target8 ta = targetsPtr[apos];
                                    Target8 tb = targetsPtr[bpos];

                                    long aOnB = Heuristic(
                                        ca.SrcX,
                                        ca.SrcY,
                                        bx,
                                        by,
                                        ca.R,
                                        ca.G,
                                        ca.B,
                                        tb.R,
                                        tb.G,
                                        tb.B,
                                        tb.Weight,
                                        prox
                                    );
                                    long bOnA = Heuristic(
                                        cb.SrcX,
                                        cb.SrcY,
                                        ax,
                                        ay,
                                        cb.R,
                                        cb.G,
                                        cb.B,
                                        ta.R,
                                        ta.G,
                                        ta.B,
                                        ta.Weight,
                                        prox
                                    );

                                    if ((ca.H - bOnA) + (cb.H - aOnB) > 0)
                                    {
                                        ca.H = aOnB;
                                        cb.H = bOnA;
                                        cellsPtr[apos] = cb;
                                        cellsPtr[bpos] = ca;
                                        localSwaps++;
                                    }
                                }

                                return localSwaps;
                            },
                            localSwaps => Interlocked.Add(ref swapsMade, localSwaps)
                        );
                    }
                }
                else
                {
                    int nMinusOne = n - 1;
                    for (int s = 0; s < swapsPerGeneration; s++)
                    {
                        ulong r = WyRand(ref seqRng);
                        int apos = (int)(((r & 0xFFFFFFFFUL) * (ulong)cellCount) >> 32);
                        int ax = canParallelizePow2 ? (apos & mask) : (apos % n);
                        int ay = canParallelizePow2 ? (apos >> shift) : (apos / n);

                        ulong r2 = WyRand(ref seqRng);
                        int bx = ax + (int)(((r2 & 0xFFFFFFFFUL) * span) >> 32) - maxDist;
                        if (bx < 0)
                            bx = 0;
                        else if (bx > nMinusOne)
                            bx = nMinusOne;

                        int by = ay + (int)(((r2 >> 32) * span) >> 32) - maxDist;
                        if (by < 0)
                            by = 0;
                        else if (by > nMinusOne)
                            by = nMinusOne;

                        int bpos = canParallelizePow2 ? ((by << shift) | bx) : (by * n + bx);
                        if (apos == bpos)
                            continue;

                        Cell16 ca = cellsPtr[apos];
                        Cell16 cb = cellsPtr[bpos];
                        Target8 ta = targetsPtr[apos];
                        Target8 tb = targetsPtr[bpos];

                        long aOnB = Heuristic(
                            ca.SrcX,
                            ca.SrcY,
                            bx,
                            by,
                            ca.R,
                            ca.G,
                            ca.B,
                            tb.R,
                            tb.G,
                            tb.B,
                            tb.Weight,
                            prox
                        );
                        long bOnA = Heuristic(
                            cb.SrcX,
                            cb.SrcY,
                            ax,
                            ay,
                            cb.R,
                            cb.G,
                            cb.B,
                            ta.R,
                            ta.G,
                            ta.B,
                            ta.Weight,
                            prox
                        );

                        if ((ca.H - bOnA) + (cb.H - aOnB) > 0)
                        {
                            ca.H = aOnB;
                            cb.H = bOnA;
                            cellsPtr[apos] = cb;
                            cellsPtr[bpos] = ca;
                            swapsMade++;
                        }
                    }
                }

                if (maxDist < 4 && swapsMade < 10)
                    break;

                int next = (int)(maxDist * options.CoolingRate);
                if (next == maxDist && maxDist > 2)
                    next = maxDist - 1;
                maxDist = Math.Max(2, next);
            }
        }

        int[] assignments = new int[cellCount];
        for (int i = 0; i < cellCount; i++)
            assignments[i] = cells[i].SrcY * n + cells[i].SrcX;

        return assignments;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong WyRand(ref ulong state)
    {
        state += 0xa0761d6478bd642fUL;
        UInt128 t = (UInt128)state * (state ^ 0xe7037ed1a0b428dbUL);
        return (ulong)((t >> 64) ^ t);
    }
}
