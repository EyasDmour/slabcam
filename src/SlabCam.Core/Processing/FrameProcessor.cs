using SlabCam.Core.Models;

namespace SlabCam.Core.Processing;

/// <summary>
/// High-throughput zero-allocation planar YUV420p crop/mirror/flip180 and BGRA32 preview converter.
/// </summary>
public sealed class FrameProcessor
{
    private int[] _mapX = [];
    private int[] _mapY = [];
    private int[] _mapCx = [];
    private int[] _mapCy = [];
    private int[] _previewMapX = [];
    private int[] _previewMapY = [];

    public unsafe void TransformYuv420(
        ReadOnlySpan<byte> src,
        FrameDimensions srcSize,
        Span<byte> dst,
        FrameDimensions dstSize,
        in FrameTransform transform)
    {
        if (!srcSize.IsValid || !dstSize.IsValid)
            return;
        if (src.Length < srcSize.Yuv420Length || dst.Length < dstSize.Yuv420Length)
            return;

        CropRect crop = CropRect.Clamped(transform.Crop.X, transform.Crop.Y, transform.Crop.W, transform.Crop.H);
        if (crop.IsFullFrame && !transform.Mirror && !transform.Flip180 && srcSize == dstSize)
        {
            src[..srcSize.Yuv420Length].CopyTo(dst);
            return;
        }

        bool flipX = transform.Mirror ^ transform.Flip180;
        bool flipY = transform.Flip180;

        BuildIndexMap(ref _mapX, dstSize.Width, crop.X, crop.W, flipX, srcSize.Width);
        BuildIndexMap(ref _mapY, dstSize.Height, crop.Y, crop.H, flipY, srcSize.Height);
        BuildIndexMap(ref _mapCx, dstSize.ChromaWidth, crop.X, crop.W, flipX, srcSize.ChromaWidth);
        BuildIndexMap(ref _mapCy, dstSize.ChromaHeight, crop.Y, crop.H, flipY, srcSize.ChromaHeight);

        fixed (byte* srcPtr = src)
        fixed (byte* dstPtr = dst)
        fixed (int* mx = _mapX)
        fixed (int* my = _mapY)
        fixed (int* mcx = _mapCx)
        fixed (int* mcy = _mapCy)
        {
            byte* srcY = srcPtr;
            byte* srcU = srcPtr + srcSize.YPlaneLength;
            byte* srcV = srcU + srcSize.ChromaPlaneLength;

            byte* dstY = dstPtr;
            byte* dstU = dstPtr + dstSize.YPlaneLength;
            byte* dstV = dstU + dstSize.ChromaPlaneLength;

            CopyPlaneMapped(srcY, srcSize.Width, dstY, dstSize.Width, dstSize.Height, mx, my);
            CopyPlaneMapped(srcU, srcSize.ChromaWidth, dstU, dstSize.ChromaWidth, dstSize.ChromaHeight, mcx, mcy);
            CopyPlaneMapped(srcV, srcSize.ChromaWidth, dstV, dstSize.ChromaWidth, dstSize.ChromaHeight, mcx, mcy);
        }
    }

    public static FrameDimensions ComputePreviewDimensions(FrameDimensions srcSize, int maxDim = 960)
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
        int maxDim = 960)
    {
        FrameDimensions outSize = ComputePreviewDimensions(srcSize, maxDim);
        if (!outSize.IsValid || srcYuv420.Length < srcSize.Yuv420Length || dstBgra32.Length < outSize.Width * outSize.Height * 4)
            return default;

        bool flipX = mirror ^ flip180;
        bool flipY = flip180;
        BuildIndexMap(ref _previewMapX, outSize.Width, 0.0, 1.0, flipX, srcSize.Width);
        BuildIndexMap(ref _previewMapY, outSize.Height, 0.0, 1.0, flipY, srcSize.Height);

        int srcW = srcSize.Width;
        int srcCw = srcSize.ChromaWidth;
        int srcCh = srcSize.ChromaHeight;
        int outW = outSize.Width;
        int outH = outSize.Height;

        fixed (byte* srcPtr = srcYuv420)
        fixed (byte* dstPtr = dstBgra32)
        fixed (int* mx = _previewMapX)
        fixed (int* my = _previewMapY)
        {
            byte* srcY = srcPtr;
            byte* srcU = srcPtr + srcSize.YPlaneLength;
            byte* srcV = srcU + srcSize.ChromaPlaneLength;

            for (int dy = 0; dy < outH; dy++)
            {
                int sy = my[dy];
                int cy = Math.Min(sy >> 1, srcCh - 1);
                byte* yRow = srcY + sy * srcW;
                byte* uRow = srcU + cy * srcCw;
                byte* vRow = srcV + cy * srcCw;
                uint* dstRow = (uint*)(dstPtr + dy * outW * 4);

                for (int dx = 0; dx < outW; dx++)
                {
                    int sx = mx[dx];
                    int cx = Math.Min(sx >> 1, srcCw - 1);
                    int c = yRow[sx] - 16;
                    int d = uRow[cx] - 128;
                    int e = vRow[cx] - 128;

                    int cScaled = 298 * c;
                    uint r = ClampByte((cScaled + 409 * e + 128) >> 8);
                    uint g = ClampByte((cScaled - 100 * d - 208 * e + 128) >> 8);
                    uint b = ClampByte((cScaled + 516 * d + 128) >> 8);

                    // Little-endian BGRA8888 packed uint: 0xAARRGGBB
                    dstRow[dx] = 0xFF000000u | (r << 16) | (g << 8) | b;
                }
            }
        }

        return outSize;
    }

    private static uint ClampByte(int value) => (uint)(value < 0 ? 0 : (value > 255 ? 255 : value));

    private static void BuildIndexMap(ref int[] map, int dstLen, double cropStart, double cropSpan, bool reverse, int srcLen)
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

    private static unsafe void CopyPlaneMapped(
        byte* srcPlane,
        int srcStride,
        byte* dstPlane,
        int dstW,
        int dstH,
        int* mapX,
        int* mapY)
    {
        for (int dy = 0; dy < dstH; dy++)
        {
            byte* srcRow = srcPlane + mapY[dy] * srcStride;
            byte* dstRow = dstPlane + dy * dstW;
            for (int dx = 0; dx < dstW; dx++)
                dstRow[dx] = srcRow[mapX[dx]];
        }
    }
}
