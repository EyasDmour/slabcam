namespace SlabCam.Sinks;

/// <summary>
/// Pure-C# NV12 / RGB32 frame blitter with aspect-ratio-preserving letterboxing/pillarboxing
/// so dynamic SlabCam changes (Portrait/Landscape, 1:1/16:9, 720p/1080p) display cleanly inside
/// whatever Media Foundation stream resolution the consuming Windows app negotiated.
/// </summary>
public static unsafe class VirtualCamFrameBlitter
{
    // Studio-black neutral video values (in YUV/NV12, UV=128 is neutral gray; UV=0 renders green!).
    public const byte StandbyY = 18;
    public const byte NeutralUv = 128;

    public static void WriteStandbyNv12(byte* dst, int dstPitch, int dstWidth, int dstHeight)
    {
        if (dst == null || dstWidth <= 0 || dstHeight <= 0 || dstPitch < dstWidth)
            return;

        for (int y = 0; y < dstHeight; y++)
            new Span<byte>(dst + (long)y * dstPitch, dstWidth).Fill(StandbyY);

        byte* dstUv = dst + (long)dstHeight * dstPitch;
        int uvHeight = dstHeight / 2;
        for (int y = 0; y < uvHeight; y++)
            new Span<byte>(dstUv + (long)y * dstPitch, dstWidth).Fill(NeutralUv);
    }

    public static void WriteStandbyRgb32(byte* dst, int dstPitch, int dstWidth, int dstHeight)
    {
        if (dst == null || dstWidth <= 0 || dstHeight <= 0)
            return;

        const uint pixel = 0xFF121216u; // BGRA dark neutral (#161212)
        for (int y = 0; y < dstHeight; y++)
        {
            uint* row = (uint*)(dst + (long)y * dstPitch);
            new Span<uint>(row, dstWidth).Fill(pixel);
        }
    }

    public static (int OffsetX, int OffsetY, int DrawW, int DrawH) ComputeEvenFitRect(
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight
    )
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
            return (0, 0, dstWidth & ~1, dstHeight & ~1);

        long lhs = (long)srcWidth * dstHeight;
        long rhs = (long)dstWidth * srcHeight;

        int drawW;
        int drawH;
        if (lhs >= rhs)
        {
            drawW = dstWidth & ~1;
            drawH = (int)Math.Clamp((long)drawW * srcHeight / srcWidth, 2, dstHeight) & ~1;
        }
        else
        {
            drawH = dstHeight & ~1;
            drawW = (int)Math.Clamp((long)drawH * srcWidth / srcHeight, 2, dstWidth) & ~1;
        }

        int offX = ((dstWidth - drawW) / 2) & ~1;
        int offY = ((dstHeight - drawH) / 2) & ~1;
        return (offX, offY, drawW, drawH);
    }

    public static void BlitNv12ToNv12(
        byte* src,
        int srcWidth,
        int srcHeight,
        byte* dst,
        int dstPitch,
        int dstWidth,
        int dstHeight
    )
    {
        if (
            src == null
            || dst == null
            || srcWidth <= 1
            || srcHeight <= 1
            || dstWidth <= 1
            || dstHeight <= 1
            || dstPitch < dstWidth
        )
            return;

        // Fast exact-match path: row-by-row memcpy directly into Frame Server buffer.
        if (srcWidth == dstWidth && srcHeight == dstHeight)
        {
            for (int y = 0; y < dstHeight; y++)
                Buffer.MemoryCopy(
                    src + (long)y * srcWidth,
                    dst + (long)y * dstPitch,
                    dstPitch,
                    dstWidth
                );

            byte* srcUv = src + (long)srcWidth * srcHeight;
            byte* dstUv = dst + (long)dstHeight * dstPitch;
            int uvHeight = dstHeight / 2;
            for (int y = 0; y < uvHeight; y++)
                Buffer.MemoryCopy(
                    srcUv + (long)y * srcWidth,
                    dstUv + (long)y * dstPitch,
                    dstPitch,
                    dstWidth
                );
            return;
        }

        // Aspect-preserving letterbox/pillarbox scaling.
        var (offX, offY, drawW, drawH) = ComputeEvenFitRect(
            srcWidth,
            srcHeight,
            dstWidth,
            dstHeight
        );

        if (offX > 0 || offY > 0 || drawW < dstWidth || drawH < dstHeight)
            WriteStandbyNv12(dst, dstPitch, dstWidth, dstHeight);

        if (drawW <= 0 || drawH <= 0)
            return;

        byte* srcUvPlane = src + (long)srcWidth * srcHeight;
        byte* dstUvPlane = dst + (long)dstHeight * dstPitch;
        int uvOffX = offX;
        int uvOffY = offY / 2;

        // Unscaled fast path: copy Y and UV rows verbatim via Buffer.MemoryCopy.
        if (drawW == srcWidth && drawH == srcHeight && (srcWidth & 1) == 0)
        {
            for (int dy = 0; dy < drawH; dy++)
            {
                Buffer.MemoryCopy(
                    src + (long)dy * srcWidth,
                    dst + (long)(offY + dy) * dstPitch + offX,
                    srcWidth,
                    srcWidth
                );
            }

            int uvRows = drawH / 2;
            for (int dy = 0; dy < uvRows; dy++)
            {
                Buffer.MemoryCopy(
                    srcUvPlane + (long)dy * srcWidth,
                    dstUvPlane + (long)(uvOffY + dy) * dstPitch + uvOffX,
                    srcWidth,
                    srcWidth
                );
            }
            return;
        }

        // 16.16 fixed-point stepping eliminates per-pixel 64-bit divisions.
        ulong stepX = ((ulong)srcWidth << 16) / (uint)drawW;
        ulong stepY = ((ulong)srcHeight << 16) / (uint)drawH;

        // Scale Y plane.
        ulong accY = 0;
        for (int dy = 0; dy < drawH; dy++)
        {
            int sy = (int)(accY >> 16);
            accY += stepY;
            byte* sRow = src + (long)sy * srcWidth;
            byte* dRow = dst + (long)(offY + dy) * dstPitch + offX;

            ulong accX = 0;
            for (int dx = 0; dx < drawW; dx++)
            {
                dRow[dx] = sRow[(int)(accX >> 16)];
                accX += stepX;
            }
        }

        // Scale interleaved UV plane (half-resolution in both axes; pairs stay aligned).
        int srcUvW = srcWidth / 2;
        int srcUvH = srcHeight / 2;
        int dstUvW = drawW / 2;
        int dstUvH = drawH / 2;
        if (dstUvW <= 0 || dstUvH <= 0)
            return;

        ulong uvStepX = ((ulong)srcUvW << 16) / (uint)dstUvW;
        ulong uvStepY = ((ulong)srcUvH << 16) / (uint)dstUvH;
        ulong uvAccY = 0;

        for (int dy = 0; dy < dstUvH; dy++)
        {
            int sy = (int)(uvAccY >> 16);
            uvAccY += uvStepY;
            byte* sRow = srcUvPlane + (long)sy * srcWidth;
            byte* dRow = dstUvPlane + (long)(uvOffY + dy) * dstPitch + uvOffX;

            ulong uvAccX = 0;
            for (int dx = 0; dx < dstUvW; dx++)
            {
                int sx = (int)(uvAccX >> 16) * 2;
                uvAccX += uvStepX;
                dRow[0] = sRow[sx];
                dRow[1] = sRow[sx + 1];
                dRow += 2;
            }
        }
    }

    public static void BlitNv12ToRgb32(
        byte* src,
        int srcWidth,
        int srcHeight,
        byte* dst,
        int dstPitch,
        int dstWidth,
        int dstHeight
    )
    {
        if (
            src == null
            || dst == null
            || srcWidth <= 1
            || srcHeight <= 1
            || dstWidth <= 1
            || dstHeight <= 1
        )
            return;

        var (offX, offY, drawW, drawH) = ComputeEvenFitRect(
            srcWidth,
            srcHeight,
            dstWidth,
            dstHeight
        );
        if (drawW <= 0 || drawH <= 0)
            return;

        if (offX > 0 || offY > 0 || drawW < dstWidth || drawH < dstHeight)
            WriteStandbyRgb32(dst, dstPitch, dstWidth, dstHeight);

        byte* srcUvPlane = src + (long)srcWidth * srcHeight;
        ulong stepX = ((ulong)srcWidth << 16) / (uint)drawW;
        ulong stepY = ((ulong)srcHeight << 16) / (uint)drawH;
        ulong accY = 0;

        for (int dy = 0; dy < drawH; dy++)
        {
            int sy = (int)(accY >> 16);
            accY += stepY;
            byte* sY = src + (long)sy * srcWidth;
            byte* sUv = srcUvPlane + (long)(sy >> 1) * srcWidth;
            byte* dPx = dst + (long)(offY + dy) * dstPitch + offX * 4;

            ulong accX = 0;
            for (int dx = 0; dx < drawW; dx++)
            {
                int sx = (int)(accX >> 16);
                accX += stepX;
                int uvIdx = sx & ~1;

                int c = sY[sx] - 16;
                int d = sUv[uvIdx] - 128;
                int e = sUv[uvIdx + 1] - 128;

                int c298 = 298 * c;
                int r = (c298 + 409 * e + 128) >> 8;
                int g = (c298 - 100 * d - 208 * e + 128) >> 8;
                int b = (c298 + 516 * d + 128) >> 8;

                dPx[0] = (byte)Math.Clamp(b, 0, 255);
                dPx[1] = (byte)Math.Clamp(g, 0, 255);
                dPx[2] = (byte)Math.Clamp(r, 0, 255);
                dPx[3] = 255;
                dPx += 4;
            }
        }
    }
}
