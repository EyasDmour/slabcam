using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using SlabCam.Models;

namespace SlabCam.Processing;

/// <summary>
/// High-throughput zero-allocation planar YUV420p crop/mirror/flip180 and BGRA32 preview converter.
/// </summary>
public sealed class FrameProcessor
{
    // Precomputed fixed-point BT.601 tables and clamp LUT for fast planar YUV420p -> BGRA32.
    private const int ClampOffset = 512;
    private static readonly int[] YTable = new int[256];
    private static readonly int[] RvTable = new int[256];
    private static readonly int[] GuTable = new int[256];
    private static readonly int[] GvTable = new int[256];
    private static readonly int[] BuTable = new int[256];
    private static readonly byte[] ClampLut = new byte[1536];

    static FrameProcessor()
    {
        for (int i = 0; i < 256; i++)
        {
            int c = i - 16;
            int uv = i - 128;
            YTable[i] = 298 * c + 128;
            RvTable[i] = 409 * uv;
            GuTable[i] = -100 * uv;
            GvTable[i] = -208 * uv;
            BuTable[i] = 516 * uv;
        }

        for (int i = 0; i < ClampLut.Length; i++)
            ClampLut[i] = (byte)Math.Clamp(i - ClampOffset, 0, 255);
    }

    private int[] _mapX = [];
    private int[] _mapY = [];
    private int[] _mapCx = [];
    private int[] _mapCy = [];
    private FrameDimensions _cachedTfSrc;
    private FrameDimensions _cachedTfDst;
    private CropRect _cachedTfCrop;
    private bool _cachedTfFlipX;
    private bool _cachedTfFlipY;

    private int[] _previewMapX = [];
    private int[] _previewMapY = [];
    private int[] _previewMapCx = [];
    private int[] _previewMapCy = [];
    private FrameDimensions _cachedPreviewSrc;
    private FrameDimensions _cachedPreviewOut;
    private bool _cachedPreviewFlipX;
    private bool _cachedPreviewFlipY;

    /// <summary>
    /// Converts a packed NV12 frame (Y plane + interleaved UV plane) into planar I420 (Y + U + V)
    /// in-place, leaving the Y plane untouched and de-interleaving UV with SIMD.
    /// </summary>
    public static unsafe void Nv12ToI420InPlace(
        Span<byte> frame,
        FrameDimensions dims,
        ref byte[] scratchV
    )
    {
        if (!dims.IsValid || frame.Length < dims.Yuv420Length)
            return;

        int chromaLen = dims.ChromaPlaneLength;
        if (scratchV.Length < chromaLen)
            scratchV = new byte[chromaLen];

        fixed (byte* framePtr = frame)
        fixed (byte* vPtr = scratchV)
        {
            byte* uv = framePtr + dims.YPlaneLength;
            int i = 0;

            if (Avx2.IsSupported && chromaLen >= 16)
            {
                Vector256<byte> mask = Vector256.Create(
                    (byte)0,
                    2,
                    4,
                    6,
                    8,
                    10,
                    12,
                    14,
                    1,
                    3,
                    5,
                    7,
                    9,
                    11,
                    13,
                    15,
                    0,
                    2,
                    4,
                    6,
                    8,
                    10,
                    12,
                    14,
                    1,
                    3,
                    5,
                    7,
                    9,
                    11,
                    13,
                    15
                );
                int limit = chromaLen - 16;
                for (; i <= limit; i += 16)
                {
                    Vector256<byte> src = Vector256.Load(uv + i * 2);
                    Vector256<byte> shuf = Avx2.Shuffle(src, mask);
                    Vector256<byte> perm = Avx2.Permute4x64(shuf.AsUInt64(), 0b11_01_10_00)
                        .AsByte();
                    perm.GetLower().Store(uv + i);
                    perm.GetUpper().Store(vPtr + i);
                }
            }
            else if (Ssse3.IsSupported && chromaLen >= 8)
            {
                Vector128<byte> mask = Vector128.Create(
                    (byte)0,
                    2,
                    4,
                    6,
                    8,
                    10,
                    12,
                    14,
                    1,
                    3,
                    5,
                    7,
                    9,
                    11,
                    13,
                    15
                );
                int limit = chromaLen - 8;
                for (; i <= limit; i += 8)
                {
                    Vector128<byte> src = Vector128.Load(uv + i * 2);
                    Vector128<byte> shuf = Ssse3.Shuffle(src, mask);
                    *(ulong*)(uv + i) = shuf.AsUInt64().GetElement(0);
                    *(ulong*)(vPtr + i) = shuf.AsUInt64().GetElement(1);
                }
            }
            else if (AdvSimd.Arm64.IsSupported && chromaLen >= 16)
            {
                int limit = chromaLen - 16;
                for (; i <= limit; i += 16)
                {
                    Vector128<byte> lo = Vector128.Load(uv + i * 2);
                    Vector128<byte> hi = Vector128.Load(uv + i * 2 + 16);
                    AdvSimd.Arm64.UnzipEven(lo, hi).Store(uv + i);
                    AdvSimd.Arm64.UnzipOdd(lo, hi).Store(vPtr + i);
                }
            }

            for (; i < chromaLen; i++)
            {
                byte uVal = uv[i * 2];
                byte vVal = uv[i * 2 + 1];
                uv[i] = uVal;
                vPtr[i] = vVal;
            }

            Buffer.MemoryCopy(vPtr, uv + chromaLen, chromaLen, chromaLen);
        }
    }

    public unsafe void TransformYuv420(
        ReadOnlySpan<byte> src,
        FrameDimensions srcSize,
        Span<byte> dst,
        FrameDimensions dstSize,
        in FrameTransform transform
    )
    {
        if (!srcSize.IsValid || !dstSize.IsValid)
            return;
        if (src.Length < srcSize.Yuv420Length || dst.Length < dstSize.Yuv420Length)
            return;

        CropRect crop = CropRect.Clamped(
            transform.Crop.X,
            transform.Crop.Y,
            transform.Crop.W,
            transform.Crop.H
        );
        if (crop.IsFullFrame && !transform.Mirror && !transform.Flip180 && srcSize == dstSize)
        {
            src[..srcSize.Yuv420Length].CopyTo(dst);
            return;
        }

        bool flipX = transform.Mirror ^ transform.Flip180;
        bool flipY = transform.Flip180;

        fixed (byte* srcPtr = src)
        fixed (byte* dstPtr = dst)
        {
            byte* srcY = srcPtr;
            byte* srcU = srcPtr + srcSize.YPlaneLength;
            byte* srcV = srcU + srcSize.ChromaPlaneLength;

            byte* dstY = dstPtr;
            byte* dstU = dstPtr + dstSize.YPlaneLength;
            byte* dstV = dstU + dstSize.ChromaPlaneLength;

            if (crop.IsFullFrame && srcSize == dstSize)
            {
                if (!flipX)
                {
                    // !flipX && flipY (since !flipX && !flipY already returned above)
                    CopyPlaneFlipY(srcY, dstY, dstSize.Width, dstSize.Height);
                    CopyPlaneFlipY(srcU, dstU, dstSize.ChromaWidth, dstSize.ChromaHeight);
                    CopyPlaneFlipY(srcV, dstV, dstSize.ChromaWidth, dstSize.ChromaHeight);
                }
                else
                {
                    CopyPlaneFlipX(srcY, dstY, dstSize.Width, dstSize.Height, flipY);
                    CopyPlaneFlipX(srcU, dstU, dstSize.ChromaWidth, dstSize.ChromaHeight, flipY);
                    CopyPlaneFlipX(srcV, dstV, dstSize.ChromaWidth, dstSize.ChromaHeight, flipY);
                }
                return;
            }

            // Cache source-to-destination coordinate LUTs until dimensions, crop, or flip change.
            if (
                _cachedTfSrc != srcSize
                || _cachedTfDst != dstSize
                || !_cachedTfCrop.Equals(crop)
                || _cachedTfFlipX != flipX
                || _cachedTfFlipY != flipY
            )
            {
                BuildIndexMap(ref _mapX, dstSize.Width, crop.X, crop.W, flipX, srcSize.Width);
                BuildIndexMap(ref _mapY, dstSize.Height, crop.Y, crop.H, flipY, srcSize.Height);
                BuildIndexMap(
                    ref _mapCx,
                    dstSize.ChromaWidth,
                    crop.X,
                    crop.W,
                    flipX,
                    srcSize.ChromaWidth
                );
                BuildIndexMap(
                    ref _mapCy,
                    dstSize.ChromaHeight,
                    crop.Y,
                    crop.H,
                    flipY,
                    srcSize.ChromaHeight
                );
                _cachedTfSrc = srcSize;
                _cachedTfDst = dstSize;
                _cachedTfCrop = crop;
                _cachedTfFlipX = flipX;
                _cachedTfFlipY = flipY;
            }

            fixed (int* mx = _mapX)
            fixed (int* my = _mapY)
            fixed (int* mcx = _mapCx)
            fixed (int* mcy = _mapCy)
            {
                CopyPlaneMapped(srcY, srcSize.Width, dstY, dstSize.Width, dstSize.Height, mx, my);
                CopyPlaneMapped(
                    srcU,
                    srcSize.ChromaWidth,
                    dstU,
                    dstSize.ChromaWidth,
                    dstSize.ChromaHeight,
                    mcx,
                    mcy
                );
                CopyPlaneMapped(
                    srcV,
                    srcSize.ChromaWidth,
                    dstV,
                    dstSize.ChromaWidth,
                    dstSize.ChromaHeight,
                    mcx,
                    mcy
                );
            }
        }
    }

    public static FrameDimensions ComputePreviewDimensions(
        FrameDimensions srcSize,
        int maxDim = 960
    )
    {
        if (!srcSize.IsValid || maxDim <= 0)
            return default;

        int maxSrc = Math.Max(srcSize.Width, srcSize.Height);
        if (maxSrc <= maxDim)
            return srcSize;

        int outW = Math.Max(2, (srcSize.Width * maxDim / maxSrc) & ~1);
        int outH = Math.Max(2, (srcSize.Height * maxDim / maxSrc) & ~1);
        return new FrameDimensions(outW, outH);
    }

    public unsafe FrameDimensions Yuv420ToBgra32(
        ReadOnlySpan<byte> srcYuv420,
        FrameDimensions srcSize,
        Span<byte> dstBgra32,
        bool mirror,
        bool flip180,
        int maxDim = 960
    )
    {
        FrameDimensions outSize = ComputePreviewDimensions(srcSize, maxDim);
        if (
            !outSize.IsValid
            || srcYuv420.Length < srcSize.Yuv420Length
            || dstBgra32.Length < outSize.Width * outSize.Height * 4
        )
            return default;

        bool flipX = mirror ^ flip180;
        bool flipY = flip180;
        int srcCw = srcSize.ChromaWidth;
        int srcCh = srcSize.ChromaHeight;
        int outW = outSize.Width;
        int outH = outSize.Height;

        if (
            _cachedPreviewSrc != srcSize
            || _cachedPreviewOut != outSize
            || _cachedPreviewFlipX != flipX
            || _cachedPreviewFlipY != flipY
        )
        {
            BuildIndexMap(ref _previewMapX, outW, 0.0, 1.0, flipX, srcSize.Width);
            BuildIndexMap(ref _previewMapY, outH, 0.0, 1.0, flipY, srcSize.Height);

            if (_previewMapCx.Length < outW)
                _previewMapCx = new int[outW];
            for (int dx = 0; dx < outW; dx++)
                _previewMapCx[dx] = Math.Min(_previewMapX[dx] >> 1, srcCw - 1);

            if (_previewMapCy.Length < outH)
                _previewMapCy = new int[outH];
            for (int dy = 0; dy < outH; dy++)
                _previewMapCy[dy] = Math.Min(_previewMapY[dy] >> 1, srcCh - 1);

            _cachedPreviewSrc = srcSize;
            _cachedPreviewOut = outSize;
            _cachedPreviewFlipX = flipX;
            _cachedPreviewFlipY = flipY;
        }

        int srcW = srcSize.Width;

        fixed (byte* srcPtr = srcYuv420)
        fixed (byte* dstPtr = dstBgra32)
        fixed (int* mx = _previewMapX)
        fixed (int* my = _previewMapY)
        fixed (int* mcx = _previewMapCx)
        fixed (int* mcy = _previewMapCy)
        fixed (int* yTbl = YTable)
        fixed (int* rvTbl = RvTable)
        fixed (int* guTbl = GuTable)
        fixed (int* gvTbl = GvTable)
        fixed (int* buTbl = BuTable)
        fixed (byte* clampLut = ClampLut)
        {
            byte* srcY = srcPtr;
            byte* srcU = srcPtr + srcSize.YPlaneLength;
            byte* srcV = srcU + srcSize.ChromaPlaneLength;

            int strips =
                outH >= 128 && Environment.ProcessorCount > 1
                    ? Math.Min(Environment.ProcessorCount, 4)
                    : 1;

            if (strips == 1)
            {
                ConvertPreviewRows(
                    srcY,
                    srcU,
                    srcV,
                    srcW,
                    srcCw,
                    dstPtr,
                    outW,
                    0,
                    outH,
                    mx,
                    my,
                    mcx,
                    mcy,
                    yTbl,
                    rvTbl,
                    guTbl,
                    gvTbl,
                    buTbl,
                    clampLut
                );
            }
            else
            {
                nint srcYAddr = (nint)srcY;
                nint srcUAddr = (nint)srcU;
                nint srcVAddr = (nint)srcV;
                nint dstAddr = (nint)dstPtr;
                nint mxAddr = (nint)mx;
                nint myAddr = (nint)my;
                nint mcxAddr = (nint)mcx;
                nint mcyAddr = (nint)mcy;
                nint yTblAddr = (nint)yTbl;
                nint rvTblAddr = (nint)rvTbl;
                nint guTblAddr = (nint)guTbl;
                nint gvTblAddr = (nint)gvTbl;
                nint buTblAddr = (nint)buTbl;
                nint clampAddr = (nint)clampLut;

                int rowsPerStrip = (outH + strips - 1) / strips;
                Parallel.For(0, strips, s =>
                {
                    int yStart = s * rowsPerStrip;
                    if (yStart >= outH)
                        return;
                    int yEnd = Math.Min(outH, yStart + rowsPerStrip);
                    ConvertPreviewRows(
                        (byte*)srcYAddr,
                        (byte*)srcUAddr,
                        (byte*)srcVAddr,
                        srcW,
                        srcCw,
                        (byte*)dstAddr,
                        outW,
                        yStart,
                        yEnd,
                        (int*)mxAddr,
                        (int*)myAddr,
                        (int*)mcxAddr,
                        (int*)mcyAddr,
                        (int*)yTblAddr,
                        (int*)rvTblAddr,
                        (int*)guTblAddr,
                        (int*)gvTblAddr,
                        (int*)buTblAddr,
                        (byte*)clampAddr
                    );
                });
            }
        }

        return outSize;
    }

    private static unsafe void ConvertPreviewRows(
        byte* srcY,
        byte* srcU,
        byte* srcV,
        int srcW,
        int srcCw,
        byte* dstPtr,
        int outW,
        int yStart,
        int yEnd,
        int* mx,
        int* my,
        int* mcx,
        int* mcy,
        int* yTbl,
        int* rvTbl,
        int* guTbl,
        int* gvTbl,
        int* buTbl,
        byte* clampLut
    )
    {
        if (Avx2.IsSupported && outW >= 8)
        {
            Vector256<int> v16 = Vector256.Create(16);
            Vector256<int> v128 = Vector256.Create(128);
            Vector256<int> v298 = Vector256.Create(298);
            Vector256<int> v409 = Vector256.Create(409);
            Vector256<int> v100 = Vector256.Create(100);
            Vector256<int> v208 = Vector256.Create(208);
            Vector256<int> v516 = Vector256.Create(516);
            Vector256<int> vZero = Vector256<int>.Zero;
            Vector256<int> v255 = Vector256.Create(255);
            Vector256<uint> vAlpha = Vector256.Create(0xFF000000u);
            int vecLimit = outW - 8;

            for (int dy = yStart; dy < yEnd; dy++)
            {
                byte* yRow = srcY + my[dy] * srcW;
                int chromaRowOffset = mcy[dy] * srcCw;
                byte* uRow = srcU + chromaRowOffset;
                byte* vRow = srcV + chromaRowOffset;
                uint* dstRow = (uint*)(dstPtr + dy * outW * 4);

                int dx = 0;
                for (; dx <= vecLimit; dx += 8)
                {
                    int cx0 = mcx[dx],
                        cx1 = mcx[dx + 1],
                        cx2 = mcx[dx + 2],
                        cx3 = mcx[dx + 3],
                        cx4 = mcx[dx + 4],
                        cx5 = mcx[dx + 5],
                        cx6 = mcx[dx + 6],
                        cx7 = mcx[dx + 7];

                    Vector256<int> yVec = Vector256.Create(
                        (int)yRow[mx[dx]],
                        yRow[mx[dx + 1]],
                        yRow[mx[dx + 2]],
                        yRow[mx[dx + 3]],
                        yRow[mx[dx + 4]],
                        yRow[mx[dx + 5]],
                        yRow[mx[dx + 6]],
                        yRow[mx[dx + 7]]
                    );
                    Vector256<int> uVec = Avx2.Subtract(
                        Vector256.Create(
                            (int)uRow[cx0],
                            uRow[cx1],
                            uRow[cx2],
                            uRow[cx3],
                            uRow[cx4],
                            uRow[cx5],
                            uRow[cx6],
                            uRow[cx7]
                        ),
                        v128
                    );
                    Vector256<int> vVec = Avx2.Subtract(
                        Vector256.Create(
                            (int)vRow[cx0],
                            vRow[cx1],
                            vRow[cx2],
                            vRow[cx3],
                            vRow[cx4],
                            vRow[cx5],
                            vRow[cx6],
                            vRow[cx7]
                        ),
                        v128
                    );

                    Vector256<int> cScaled = Avx2.Add(
                        Avx2.MultiplyLow(Avx2.Subtract(yVec, v16), v298),
                        v128
                    );
                    Vector256<int> r = Avx2.Max(
                        vZero,
                        Avx2.Min(
                            v255,
                            Avx2.ShiftRightArithmetic(
                                Avx2.Add(cScaled, Avx2.MultiplyLow(v409, vVec)),
                                8
                            )
                        )
                    );
                    Vector256<int> g = Avx2.Max(
                        vZero,
                        Avx2.Min(
                            v255,
                            Avx2.ShiftRightArithmetic(
                                Avx2.Subtract(
                                    Avx2.Subtract(cScaled, Avx2.MultiplyLow(v100, uVec)),
                                    Avx2.MultiplyLow(v208, vVec)
                                ),
                                8
                            )
                        )
                    );
                    Vector256<int> b = Avx2.Max(
                        vZero,
                        Avx2.Min(
                            v255,
                            Avx2.ShiftRightArithmetic(
                                Avx2.Add(cScaled, Avx2.MultiplyLow(v516, uVec)),
                                8
                            )
                        )
                    );

                    Vector256<uint> bgra = Avx2.Or(
                        Avx2.Or(vAlpha, Avx2.ShiftLeftLogical(r.AsUInt32(), 16)),
                        Avx2.Or(Avx2.ShiftLeftLogical(g.AsUInt32(), 8), b.AsUInt32())
                    );
                    bgra.Store(dstRow + dx);
                }

                for (; dx < outW; dx++)
                {
                    int cx = mcx[dx];
                    int cScaled = yTbl[yRow[mx[dx]]];
                    byte uVal = uRow[cx];
                    byte vVal = vRow[cx];

                    uint r = clampLut[ClampOffset + ((cScaled + rvTbl[vVal]) >> 8)];
                    uint g = clampLut[ClampOffset + ((cScaled + guTbl[uVal] + gvTbl[vVal]) >> 8)];
                    uint b = clampLut[ClampOffset + ((cScaled + buTbl[uVal]) >> 8)];
                    dstRow[dx] = 0xFF000000u | (r << 16) | (g << 8) | b;
                }
            }
            return;
        }

        for (int dy = yStart; dy < yEnd; dy++)
        {
            byte* yRow = srcY + my[dy] * srcW;
            int chromaRowOffset = mcy[dy] * srcCw;
            byte* uRow = srcU + chromaRowOffset;
            byte* vRow = srcV + chromaRowOffset;
            uint* dstRow = (uint*)(dstPtr + dy * outW * 4);

            for (int dx = 0; dx < outW; dx++)
            {
                int cx = mcx[dx];
                int cScaled = yTbl[yRow[mx[dx]]];
                byte uVal = uRow[cx];
                byte vVal = vRow[cx];

                uint r = clampLut[ClampOffset + ((cScaled + rvTbl[vVal]) >> 8)];
                uint g = clampLut[ClampOffset + ((cScaled + guTbl[uVal] + gvTbl[vVal]) >> 8)];
                uint b = clampLut[ClampOffset + ((cScaled + buTbl[uVal]) >> 8)];

                // Little-endian BGRA8888 packed uint: 0xAARRGGBB
                dstRow[dx] = 0xFF000000u | (r << 16) | (g << 8) | b;
            }
        }
    }

    private static void BuildIndexMap(
        ref int[] map,
        int dstLen,
        double cropStart,
        double cropSpan,
        bool reverse,
        int srcLen
    )
    {
        if (map.Length < dstLen)
            map = new int[dstLen];

        for (int i = 0; i < dstLen; i++)
        {
            double u = (i + 0.5) / dstLen;
            double o = cropStart + u * cropSpan;
            if (reverse)
                o = 1.0 - o;
            int s = (int)Math.Floor(o * srcLen);
            map[i] = Math.Clamp(s, 0, srcLen - 1);
        }
    }

    private static unsafe void CopyPlaneFlipY(byte* srcPlane, byte* dstPlane, int width, int height)
    {
        int strips =
            height >= 128 && Environment.ProcessorCount > 1
                ? Math.Min(Environment.ProcessorCount, 8)
                : 1;

        if (strips == 1)
        {
            for (int dy = 0; dy < height; dy++)
                Buffer.MemoryCopy(
                    srcPlane + (height - 1 - dy) * width,
                    dstPlane + dy * width,
                    width,
                    width
                );
            return;
        }

        nint srcAddr = (nint)srcPlane;
        nint dstAddr = (nint)dstPlane;
        int rowsPerStrip = (height + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int yStart = s * rowsPerStrip;
            if (yStart >= height)
                return;
            int yEnd = Math.Min(height, yStart + rowsPerStrip);
            byte* sp = (byte*)srcAddr;
            byte* dp = (byte*)dstAddr;
            for (int dy = yStart; dy < yEnd; dy++)
                Buffer.MemoryCopy(sp + (height - 1 - dy) * width, dp + dy * width, width, width);
        });
    }

    private static unsafe void CopyPlaneFlipX(
        byte* srcPlane,
        byte* dstPlane,
        int width,
        int height,
        bool flipY
    )
    {
        int strips =
            height >= 128 && Environment.ProcessorCount > 1
                ? Math.Min(Environment.ProcessorCount, 4)
                : 1;

        if (strips == 1)
        {
            CopyPlaneFlipXRows(srcPlane, dstPlane, width, height, 0, height, flipY);
            return;
        }

        nint srcAddr = (nint)srcPlane;
        nint dstAddr = (nint)dstPlane;
        int rowsPerStrip = (height + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int yStart = s * rowsPerStrip;
            if (yStart >= height)
                return;
            int yEnd = Math.Min(height, yStart + rowsPerStrip);
            CopyPlaneFlipXRows((byte*)srcAddr, (byte*)dstAddr, width, height, yStart, yEnd, flipY);
        });
    }

    private static unsafe void CopyPlaneFlipXRows(
        byte* srcPlane,
        byte* dstPlane,
        int width,
        int height,
        int yStart,
        int yEnd,
        bool flipY
    )
    {
        if (Avx2.IsSupported && width >= 32)
        {
            Vector256<byte> revMask = Vector256.Create(
                (byte)15,
                14,
                13,
                12,
                11,
                10,
                9,
                8,
                7,
                6,
                5,
                4,
                3,
                2,
                1,
                0,
                15,
                14,
                13,
                12,
                11,
                10,
                9,
                8,
                7,
                6,
                5,
                4,
                3,
                2,
                1,
                0
            );
            int limit = width - 32;
            int lastCol = width - 1;
            for (int dy = yStart; dy < yEnd; dy++)
            {
                int sy = flipY ? height - 1 - dy : dy;
                byte* srcRow = srcPlane + sy * width;
                byte* srcEnd = srcRow + lastCol;
                byte* dstRow = dstPlane + dy * width;
                int dx = 0;
                for (; dx <= limit; dx += 32)
                {
                    Vector256<byte> v = Vector256.Load(srcRow + width - 32 - dx);
                    v = Avx2.Shuffle(v, revMask);
                    Avx2.Permute2x128(v, v, 0x01).Store(dstRow + dx);
                }
                for (; dx < width; dx++)
                    dstRow[dx] = *(srcEnd - dx);
            }
            return;
        }

        if ((Ssse3.IsSupported || AdvSimd.Arm64.IsSupported) && width >= 16)
        {
            Vector128<byte> revMask = Vector128.Create(
                (byte)15,
                14,
                13,
                12,
                11,
                10,
                9,
                8,
                7,
                6,
                5,
                4,
                3,
                2,
                1,
                0
            );
            int limit = width - 16;
            int lastCol = width - 1;
            for (int dy = yStart; dy < yEnd; dy++)
            {
                int sy = flipY ? height - 1 - dy : dy;
                byte* srcRow = srcPlane + sy * width;
                byte* srcEnd = srcRow + lastCol;
                byte* dstRow = dstPlane + dy * width;
                int dx = 0;
                for (; dx <= limit; dx += 16)
                {
                    Vector128<byte> v = Vector128.Load(srcRow + width - 16 - dx);
                    Vector128<byte> reversed = Ssse3.IsSupported
                        ? Ssse3.Shuffle(v, revMask)
                        : AdvSimd.Arm64.VectorTableLookup(v, revMask);
                    reversed.Store(dstRow + dx);
                }
                for (; dx < width; dx++)
                    dstRow[dx] = *(srcEnd - dx);
            }
            return;
        }

        int lastScalarCol = width - 1;
        for (int dy = yStart; dy < yEnd; dy++)
        {
            int sy = flipY ? height - 1 - dy : dy;
            byte* srcEnd = srcPlane + sy * width + lastScalarCol;
            byte* dstRow = dstPlane + dy * width;
            for (int dx = 0; dx < width; dx++)
                dstRow[dx] = *(srcEnd - dx);
        }
    }

    private static unsafe void CopyPlaneMapped(
        byte* srcPlane,
        int srcStride,
        byte* dstPlane,
        int dstW,
        int dstH,
        int* mapX,
        int* mapY
    )
    {
        int strips =
            dstH >= 128 && Environment.ProcessorCount > 1
                ? Math.Min(Environment.ProcessorCount, 8)
                : 1;

        if (strips == 1)
        {
            CopyPlaneMappedRows(srcPlane, srcStride, dstPlane, dstW, 0, dstH, mapX, mapY);
            return;
        }

        nint srcAddr = (nint)srcPlane;
        nint dstAddr = (nint)dstPlane;
        nint mxAddr = (nint)mapX;
        nint myAddr = (nint)mapY;
        int rowsPerStrip = (dstH + strips - 1) / strips;
        Parallel.For(0, strips, s =>
        {
            int yStart = s * rowsPerStrip;
            if (yStart >= dstH)
                return;
            int yEnd = Math.Min(dstH, yStart + rowsPerStrip);
            CopyPlaneMappedRows(
                (byte*)srcAddr,
                srcStride,
                (byte*)dstAddr,
                dstW,
                yStart,
                yEnd,
                (int*)mxAddr,
                (int*)myAddr
            );
        });
    }

    private static unsafe void CopyPlaneMappedRows(
        byte* srcPlane,
        int srcStride,
        byte* dstPlane,
        int dstW,
        int yStart,
        int yEnd,
        int* mapX,
        int* mapY
    )
    {
        for (int dy = yStart; dy < yEnd; dy++)
        {
            byte* srcRow = srcPlane + mapY[dy] * srcStride;
            byte* dstRow = dstPlane + dy * dstW;
            for (int dx = 0; dx < dstW; dx++)
                dstRow[dx] = srcRow[mapX[dx]];
        }
    }
}
