// Adapted from Spu7Nix/obamify (MIT License, Copyright (c) 2025 Spu7Nix)
// https://github.com/Spu7Nix/obamify

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SlabCam.Models;

namespace SlabCam.Effects;

/// <summary>
/// Fluid particle morph simulation (adapted from Spu7Nix/obamify <c>morph_sim.rs</c>)
/// that animates pixel cells from a full-frame snapshot into a centered 1:1 target square
/// and splats/upscales directly into YUV420p without per-frame heap allocations.
/// </summary>
public sealed class ObamifyMorphSim
{
    private const float SimSquare = 512.0f;
    private const float FixedStepSeconds = 1.0f / 60.0f;

    private struct Particle
    {
        public float PosX;
        public float PosY;
        public float DstX;
        public float DstY;
        public float VelX;
        public float VelY;
        public float AccX;
        public float AccY;
        public ushort DstCol;
        public ushort DstRow;
        public byte Y;
        public byte U;
        public byte V;
    }

    private readonly ObamifyOptions _options;
    private readonly FrameDimensions _dims;
    private readonly int _gridSize;
    private readonly int _cellCount;
    private readonly int _canvasScale;
    private readonly Particle[] _particles;

    private readonly float _simW;
    private readonly float _simH;
    private readonly float _pixelSize;
    private readonly float _personalSpace;
    private readonly int _gridCols;
    private readonly int _gridRows;
    private readonly int[] _gridHead;
    private readonly int[] _gridNext;

    private readonly int _canvasW;
    private readonly int _canvasH;
    private readonly int _settledBaseX;
    private readonly int _settledBaseY;
    private readonly byte[] _canvasY;
    private readonly byte[] _canvasU;
    private readonly byte[] _canvasV;
    private readonly int[] _yMapX;
    private readonly int[] _yMapY;
    private readonly int[] _cMapX;
    private readonly int[] _cMapY;

    private int _age;
    private double _stepAccumulator;

    public ObamifyMorphSim(
        FrameDimensions dims,
        int gridSize,
        ReadOnlySpan<byte> sourceYuv,
        ReadOnlySpan<int> assignments,
        ObamifyOptions? options = null
    )
    {
        _options = options ?? ObamifyOptions.Default;
        _dims = dims;
        _gridSize = gridSize;
        _cellCount = gridSize * gridSize;
        _canvasScale = gridSize >= 192 ? 1 : 2;

        if (sourceYuv.Length < _cellCount * 3)
            throw new ArgumentException(
                $"Expected at least {_cellCount * 3} YUV bytes.",
                nameof(sourceYuv)
            );
        if (assignments.Length < _cellCount)
            throw new ArgumentException(
                $"Expected at least {_cellCount} assignment entries.",
                nameof(assignments)
            );

        float aspect = (float)dims.Width / dims.Height;
        if (dims.Width >= dims.Height)
        {
            _simH = SimSquare;
            _simW = SimSquare * aspect;
            _canvasH = gridSize * _canvasScale;
            _canvasW = Math.Max(
                gridSize * _canvasScale,
                MakeEven((int)MathF.Round(_canvasH * aspect))
            );
        }
        else
        {
            _simW = SimSquare;
            _simH = SimSquare / aspect;
            _canvasW = gridSize * _canvasScale;
            _canvasH = Math.Max(
                gridSize * _canvasScale,
                MakeEven((int)MathF.Round(_canvasW / aspect))
            );
        }

        _pixelSize = SimSquare / gridSize;
        _personalSpace = _pixelSize * _options.PersonalSpace;
        _gridCols = Math.Max(1, (int)MathF.Ceiling(_simW / _pixelSize));
        _gridRows = Math.Max(1, (int)MathF.Ceiling(_simH / _pixelSize));
        _gridHead = new int[_gridCols * _gridRows];
        _gridNext = new int[_cellCount];

        float offsetX = (_simW - SimSquare) * 0.5f;
        float offsetY = (_simH - SimSquare) * 0.5f;
        float srcCellW = _simW / gridSize;
        float srcCellH = _simH / gridSize;

        _particles = new Particle[_cellCount];
        for (int dstIdx = 0; dstIdx < _cellCount; dstIdx++)
        {
            int srcIdx = assignments[dstIdx];
            int sx = srcIdx % gridSize;
            int sy = srcIdx / gridSize;
            int dx = dstIdx % gridSize;
            int dy = dstIdx / gridSize;
            int yuvIdx = srcIdx * 3;

            _particles[dstIdx] = new Particle
            {
                PosX = (sx + 0.5f) * srcCellW,
                PosY = (sy + 0.5f) * srcCellH,
                DstX = offsetX + (dx + 0.5f) * _pixelSize,
                DstY = offsetY + (dy + 0.5f) * _pixelSize,
                DstCol = (ushort)dx,
                DstRow = (ushort)dy,
                Y = sourceYuv[yuvIdx],
                U = sourceYuv[yuvIdx + 1],
                V = sourceYuv[yuvIdx + 2],
            };
        }

        int squareCanvas = gridSize * _canvasScale;
        _settledBaseX = (_canvasW - squareCanvas) / 2;
        _settledBaseY = (_canvasH - squareCanvas) / 2;

        int canvasPixels = _canvasW * _canvasH;
        _canvasY = new byte[canvasPixels];
        _canvasU = new byte[canvasPixels];
        _canvasV = new byte[canvasPixels];

        _yMapX = new int[dims.Width];
        _yMapY = new int[dims.Height];
        for (int x = 0; x < dims.Width; x++)
            _yMapX[x] = Math.Clamp((int)((long)x * _canvasW / dims.Width), 0, _canvasW - 1);
        for (int y = 0; y < dims.Height; y++)
            _yMapY[y] = Math.Clamp((int)((long)y * _canvasH / dims.Height), 0, _canvasH - 1);

        int cw = dims.ChromaWidth;
        int ch = dims.ChromaHeight;
        _cMapX = new int[cw];
        _cMapY = new int[ch];
        for (int cx = 0; cx < cw; cx++)
            _cMapX[cx] = Math.Clamp(
                (int)(((long)cx * 2 + 1) * _canvasW / dims.Width),
                0,
                _canvasW - 1
            );
        for (int cy = 0; cy < ch; cy++)
            _cMapY[cy] = Math.Clamp(
                (int)(((long)cy * 2 + 1) * _canvasH / dims.Height),
                0,
                _canvasH - 1
            );
    }

    public int Age => _age;
    public bool IsSettled => _age >= _options.SettleAge;

    public (float SimWidth, float SimHeight) SimulationBounds => (_simW, _simH);

    public float ComputeMeanSpeed()
    {
        if (_particles.Length == 0)
            return 0.0f;

        double sum = 0.0;
        for (int i = 0; i < _particles.Length; i++)
        {
            ref readonly Particle p = ref _particles[i];
            sum += MathF.Sqrt(p.VelX * p.VelX + p.VelY * p.VelY);
        }
        return (float)(sum / _particles.Length);
    }

    public bool HasAnyNonFiniteState()
    {
        for (int i = 0; i < _particles.Length; i++)
        {
            ref readonly Particle p = ref _particles[i];
            if (
                !float.IsFinite(p.PosX)
                || !float.IsFinite(p.PosY)
                || !float.IsFinite(p.VelX)
                || !float.IsFinite(p.VelY)
            )
                return true;
        }
        return false;
    }

    public void Advance(double dtSeconds)
    {
        if (IsSettled)
            return;

        if (dtSeconds <= 0.0 || !double.IsFinite(dtSeconds))
            dtSeconds = FixedStepSeconds;

        _stepAccumulator = Math.Min(_stepAccumulator + dtSeconds, FixedStepSeconds * 4.5);
        int steps = 0;
        while (_stepAccumulator >= FixedStepSeconds && steps < 4 && !IsSettled)
        {
            Step();
            _stepAccumulator -= FixedStepSeconds;
            steps++;
        }
    }

    public void Step()
    {
        if (IsSettled)
            return;

        Array.Fill(_gridHead, -1);
        float invCell = 1.0f / _pixelSize;

        for (int i = 0; i < _particles.Length; i++)
        {
            ref readonly Particle p = ref _particles[i];
            int gx = Math.Clamp((int)(p.PosX * invCell), 0, _gridCols - 1);
            int gy = Math.Clamp((int)(p.PosY * invCell), 0, _gridRows - 1);
            int cellIdx = gy * _gridCols + gx;
            _gridNext[i] = _gridHead[cellIdx];
            _gridHead[cellIdx] = i;
        }

        float wallSpace = _personalSpace * 0.5f;
        float progress = Math.Clamp(_age / (float)Math.Max(1, _options.SettleAge), 0.0f, 1.0f);
        float dstPull = 0.0006f + 0.022f * SmoothStep(0.0f, 0.72f, progress);
        float crowdScale = 1.0f - SmoothStep(0.55f, 0.88f, progress);
        float personalSpaceSq = _personalSpace * _personalSpace;
        float alignment = _options.AlignmentFactor * crowdScale;

        if (_particles.Length >= 8192)
        {
            Parallel.ForEach(Partitioner.Create(0, _particles.Length, 512), range =>
            {
                for (int i = range.Item1; i < range.Item2; i++)
                    ComputeParticleForce(
                        i,
                        wallSpace,
                        dstPull,
                        crowdScale,
                        personalSpaceSq,
                        alignment,
                        invCell
                    );
            });
        }
        else
        {
            for (int i = 0; i < _particles.Length; i++)
                ComputeParticleForce(
                    i,
                    wallSpace,
                    dstPull,
                    crowdScale,
                    personalSpaceSq,
                    alignment,
                    invCell
                );
        }

        float damp = 0.955f - 0.115f * SmoothStep(0.50f, 0.92f, progress);
        float maxVel = _options.MaxVelocity;
        for (int i = 0; i < _particles.Length; i++)
        {
            ref Particle p = ref _particles[i];
            float vx = (p.VelX + p.AccX) * damp;
            float vy = (p.VelY + p.AccY) * damp;
            if (!float.IsFinite(vx))
                vx = 0.0f;
            if (!float.IsFinite(vy))
                vy = 0.0f;

            p.VelX = vx;
            p.VelY = vy;
            p.AccX = 0.0f;
            p.AccY = 0.0f;

            float stepX = Math.Clamp(vx, -maxVel, maxVel);
            float stepY = Math.Clamp(vy, -maxVel, maxVel);
            p.PosX = Math.Clamp(p.PosX + stepX, 0.0f, _simW);
            p.PosY = Math.Clamp(p.PosY + stepY, 0.0f, _simH);
        }

        _age++;
    }

    private void ComputeParticleForce(
        int i,
        float wallSpace,
        float dstPull,
        float crowdScale,
        float personalSpaceSq,
        float alignment,
        float invCell
    )
    {
        ref Particle p = ref _particles[i];
        float posX = p.PosX;
        float posY = p.PosY;
        float accX = 0.0f;
        float accY = 0.0f;

        // Wall repulsion inside [0, _simW] x [0, _simH].
        if (posX < wallSpace)
            accX += (wallSpace - posX) / wallSpace;
        else if (posX > _simW - wallSpace)
            accX -= (posX - (_simW - wallSpace)) / wallSpace;

        if (posY < wallSpace)
            accY += (wallSpace - posY) / wallSpace;
        else if (posY > _simH - wallSpace)
            accY -= (posY - (_simH - wallSpace)) / wallSpace;

        // Capped linear spring pull: gentle ease-in, steady swirl, natural ease-out deceleration near destination.
        accX += (p.DstX - posX) * dstPull;
        accY += (p.DstY - posY) * dstPull;

        // 3x3 neighborhood repulsion + stroke cohesion + boid velocity alignment.
        int col = Math.Clamp((int)(posX * invCell), 0, _gridCols - 1);
        int row = Math.Clamp((int)(posY * invCell), 0, _gridRows - 1);
        int minX = Math.Max(0, col - 1);
        int maxX = Math.Min(_gridCols - 1, col + 1);
        int minY = Math.Max(0, row - 1);
        int maxY = Math.Min(_gridRows - 1, row + 1);

        float avgVelX = 0.0f;
        float avgVelY = 0.0f;
        float weightSum = 0.0f;

        for (int ny = minY; ny <= maxY; ny++)
        {
            int rowBase = ny * _gridCols;
            for (int nx = minX; nx <= maxX; nx++)
            {
                int other = _gridHead[rowBase + nx];
                while (other != -1)
                {
                    if (other != i)
                    {
                        ref readonly Particle o = ref _particles[other];
                        float odx = o.PosX - posX;
                        float ody = o.PosY - posY;
                        float distSq = odx * odx + ody * ody;
                        if (distSq < personalSpaceSq)
                        {
                            if (distSq > 1e-6f)
                            {
                                float dist = MathF.Sqrt(distSq);
                                float weight =
                                    (1.0f / dist) * (_personalSpace - dist) / _personalSpace;
                                float netForce = -0.2f * weight * crowdScale;
                                accX += odx * netForce;
                                accY += ody * netForce;

                                avgVelX += o.VelX * weight;
                                avgVelY += o.VelY * weight;
                                weightSum += weight;
                            }
                            else
                            {
                                // Deterministic tiny push to separate identical overlapping positions.
                                uint h = (uint)(i * 747796405 + other * 2891336453 + _age);
                                h ^= h >> 16;
                                float rx = ((h & 0xFF) / 255.0f - 0.5f) * 0.1f * crowdScale;
                                float ry = (((h >> 8) & 0xFF) / 255.0f - 0.5f) * 0.1f * crowdScale;
                                accX += rx;
                                accY += ry;
                            }
                        }
                    }

                    other = _gridNext[other];
                }
            }
        }

        if (weightSum > 0.0f)
        {
            avgVelX /= weightSum;
            avgVelY /= weightSum;
            accX += (avgVelX - p.VelX) * alignment;
            accY += (avgVelY - p.VelY) * alignment;
        }

        p.AccX = accX;
        p.AccY = accY;
    }

    public unsafe void RenderYuv420(Span<byte> outputYuv420)
    {
        if (outputYuv420.Length < _dims.Yuv420Length)
            throw new ArgumentException("Output YUV420 buffer too small.", nameof(outputYuv420));

        // Clear canvas to limited-range black.
        Array.Fill(_canvasY, (byte)16);
        Array.Fill(_canvasU, (byte)128);
        Array.Fill(_canvasV, (byte)128);

        if (IsSettled)
        {
            // Render exact crisp 1x1 or 2x2 tiles in the centered 1:1 square so the settled frame has zero holes.
            if (_canvasScale == 1)
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    ref readonly Particle p = ref _particles[i];
                    int px = _settledBaseX + p.DstCol;
                    int py = _settledBaseY + p.DstRow;
                    int idx = py * _canvasW + px;
                    _canvasY[idx] = p.Y;
                    _canvasU[idx] = p.U;
                    _canvasV[idx] = p.V;
                }
            }
            else
            {
                for (int i = 0; i < _particles.Length; i++)
                {
                    ref readonly Particle p = ref _particles[i];
                    int px = _settledBaseX + p.DstCol * 2;
                    int py = _settledBaseY + p.DstRow * 2;
                    byte y = p.Y,
                        u = p.U,
                        v = p.V;

                    int idx0 = py * _canvasW + px;
                    int idx1 = idx0 + _canvasW;
                    _canvasY[idx0] = y;
                    _canvasY[idx0 + 1] = y;
                    _canvasY[idx1] = y;
                    _canvasY[idx1 + 1] = y;

                    _canvasU[idx0] = u;
                    _canvasU[idx0 + 1] = u;
                    _canvasU[idx1] = u;
                    _canvasU[idx1 + 1] = u;

                    _canvasV[idx0] = v;
                    _canvasV[idx0 + 1] = v;
                    _canvasV[idx1] = v;
                    _canvasV[idx1 + 1] = v;
                }
            }
        }
        else
        {
            float snapT = Math.Clamp(
                (_age - _options.SnapStartAge)
                    / (float)Math.Max(1, _options.SettleAge - _options.SnapStartAge),
                0.0f,
                1.0f
            );
            float invSnap = 1.0f - snapT;
            float snap = 1.0f - invSnap * invSnap * invSnap;
            float shrinkT = SmoothStep(0.0f, _options.SnapStartAge, _age);
            float initHalfW = (float)_canvasW / (2.0f * _gridSize) + 0.15f;
            float initHalfH = (float)_canvasH / (2.0f * _gridSize) + 0.15f;
            float minHalf = _canvasScale == 1 ? 0.65f : 1.15f;
            float halfW = initHalfW + (minHalf - initHalfW) * shrinkT;
            float halfH = initHalfH + (minHalf - initHalfH) * shrinkT;

            float scaleX = _canvasW / _simW;
            float scaleY = _canvasH / _simH;
            int maxX = _canvasW - 1;
            int maxY = _canvasH - 1;

            for (int i = 0; i < _particles.Length; i++)
            {
                ref readonly Particle p = ref _particles[i];
                float sx = p.PosX + (p.DstX - p.PosX) * snap;
                float sy = p.PosY + (p.DstY - p.PosY) * snap;
                float cx = sx * scaleX;
                float cy = sy * scaleY;

                int x0 = Math.Clamp((int)MathF.Floor(cx - halfW + 0.5f), 0, maxX);
                int x1 = Math.Clamp((int)MathF.Ceiling(cx + halfW - 0.5f), x0, maxX);
                int y0 = Math.Clamp((int)MathF.Floor(cy - halfH + 0.5f), 0, maxY);
                int y1 = Math.Clamp((int)MathF.Ceiling(cy + halfH - 0.5f), y0, maxY);

                byte y = p.Y,
                    u = p.U,
                    v = p.V;
                for (int py = y0; py <= y1; py++)
                {
                    int rowOffset = py * _canvasW;
                    for (int px = x0; px <= x1; px++)
                    {
                        int idx = rowOffset + px;
                        _canvasY[idx] = y;
                        _canvasU[idx] = u;
                        _canvasV[idx] = v;
                    }
                }
            }
        }

        // Upscale internal YUV canvas -> destination YUV420p planes using precomputed maps.
        int dstW = _dims.Width;
        int dstH = _dims.Height;
        int dstCw = _dims.ChromaWidth;
        int dstCh = _dims.ChromaHeight;
        int yPlaneLen = _dims.YPlaneLength;
        int cPlaneLen = _dims.ChromaPlaneLength;

        fixed (byte* dstPtr = outputYuv420)
        fixed (byte* canY = _canvasY)
        fixed (byte* canU = _canvasU)
        fixed (byte* canV = _canvasV)
        fixed (int* mapX = _yMapX)
        fixed (int* mapY = _yMapY)
        fixed (int* cMapX = _cMapX)
        fixed (int* cMapY = _cMapY)
        {
            byte* dstY = dstPtr;
            for (int y = 0; y < dstH; y++)
            {
                byte* srcRow = canY + mapY[y] * _canvasW;
                byte* dstRow = dstY + y * dstW;
                for (int x = 0; x < dstW; x++)
                    dstRow[x] = srcRow[mapX[x]];
            }

            byte* dstU = dstPtr + yPlaneLen;
            byte* dstV = dstU + cPlaneLen;
            for (int cy = 0; cy < dstCh; cy++)
            {
                int rowOffset = cMapY[cy] * _canvasW;
                byte* srcURow = canU + rowOffset;
                byte* srcVRow = canV + rowOffset;
                byte* dstURow = dstU + cy * dstCw;
                byte* dstVRow = dstV + cy * dstCw;

                for (int cx = 0; cx < dstCw; cx++)
                {
                    int sx = cMapX[cx];
                    dstURow[cx] = srcURow[sx];
                    dstVRow[cx] = srcVRow[sx];
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep(float edge0, float edge1, float x)
    {
        if (edge1 <= edge0)
            return x >= edge1 ? 1.0f : 0.0f;
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    private static int MakeEven(int value) => value & ~1;
}
