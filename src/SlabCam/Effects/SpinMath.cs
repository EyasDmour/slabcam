using SlabCam.Models;

namespace SlabCam.Effects;

/// <summary>
/// Pure 2D planar-homography math emulating a camera pane spinning in 3D space without a 3D engine.
/// </summary>
public static class SpinMath
{
    private readonly record struct PlaneHomography(
        float Dx,
        float Dy,
        float D0,
        float Ux,
        float Uy,
        float U0,
        float Vx,
        float Vy,
        float V0
    );

    public static double Smootherstep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0)
            return x >= edge1 ? 1.0 : 0.0;

        double u = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return u * u * u * (u * (u * 6.0 - 15.0) + 10.0);
    }

    public static double ScaleAt(double progress, double minScale = 0.5)
    {
        double t = Math.Clamp(progress, 0.0, 1.0);
        double zoomOut = Smootherstep(0.0, 0.28, t);
        double zoomIn = 1.0 - Smootherstep(0.72, 1.0, t);
        return 1.0 - (1.0 - minScale) * (zoomOut * zoomIn);
    }

    public static double AngleAt(double progress, double turns = 1.0)
    {
        double spinU = Smootherstep(0.10, 0.90, Math.Clamp(progress, 0.0, 1.0));
        return spinU * (2.0 * Math.PI) * turns;
    }

    public static (double X, double Y, double Z) PickRandomTumbleAxis(
        Random random,
        double maxAxisZ = 0.45
    )
    {
        double clampedMaxZ = Math.Clamp(maxAxisZ, 0.0, 0.95);
        double phi = random.NextDouble() * (2.0 * Math.PI);
        double kz = -clampedMaxZ + random.NextDouble() * (2.0 * clampedMaxZ);
        double xy = Math.Sqrt(Math.Max(0.0, 1.0 - kz * kz));
        return (xy * Math.Cos(phi), xy * Math.Sin(phi), kz);
    }

    public static unsafe void RenderSpinYuv420(
        ReadOnlySpan<byte> srcYuv420,
        Span<byte> dstYuv420,
        FrameDimensions dims,
        double progress,
        double axisX,
        double axisY,
        double axisZ,
        SpinOptions? options = null
    )
    {
        if (!dims.IsValid)
            return;

        int dstW = dims.Width;
        int dstH = dims.Height;
        int yBytes = dims.YPlaneLength;
        int cBytes = dims.ChromaPlaneLength;
        int frameBytes = dims.Yuv420Length;
        if (srcYuv420.Length < frameBytes || dstYuv420.Length < frameBytes)
            return;

        if (progress <= 1e-4 || progress >= 1.0 - 1e-4)
        {
            srcYuv420[..frameBytes].CopyTo(dstYuv420);
            return;
        }

        SpinOptions opts = options ?? SpinOptions.Default;

        // Fill output with limited-range BT.601 video black (Y=16, U=128, V=128).
        dstYuv420[..yBytes].Fill(16);
        dstYuv420.Slice(yBytes, cBytes).Fill(128);
        dstYuv420.Slice(yBytes + cBytes, cBytes).Fill(128);

        double kx = axisX;
        double ky = axisY;
        double kz = axisZ;
        double axisLen = Math.Sqrt(kx * kx + ky * ky + kz * kz);
        if (axisLen < 1e-6)
        {
            kx = 0.0;
            ky = 1.0;
            kz = 0.0;
        }
        else
        {
            kx /= axisLen;
            ky /= axisLen;
            kz /= axisLen;
        }

        double scale = ScaleAt(progress, opts.MinScale);
        double angle = AngleAt(progress, opts.Turns);
        double denomScale = Math.Max(1e-3, 1.0 - opts.MinScale);
        double env = Math.Clamp((1.0 - scale) / denomScale, 0.0, 1.0);
        double focal = opts.FocalLength;
        double zc = focal / Math.Max(0.1, scale);

        // Rodrigues' 3D rotation formula on canonical card basis (U, V, N).
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        double omc = 1.0 - c;

        double ux = c + kx * kx * omc;
        double uy = ky * kx * omc + kz * s;
        double uz = kz * kx * omc - ky * s;

        double vx = kx * ky * omc - kz * s;
        double vy = c + ky * ky * omc;
        double vz = kz * ky * omc + kx * s;

        double nx = kx * kz * omc + ky * s;
        double ny = ky * kz * omc - kx * s;
        double nz = c + kz * kz * omc;

        // Edge-on viewing angle has zero projected area.
        if (Math.Abs(nz) < 1e-4)
            return;

        double halfRef = 0.5 * Math.Max(dstW, dstH);
        double hx = (0.5 * dstW) / halfRef;
        double hy = (0.5 * dstH) / halfRef;

        int minX = dstW - 1;
        int maxX = 0;
        int minY = dstH - 1;
        int maxY = 0;
        bool fullBox = false;
        for (int cySign = -1; cySign <= 1 && !fullBox; cySign += 2)
        {
            for (int cxSign = -1; cxSign <= 1; cxSign += 2)
            {
                double px = cxSign * hx * ux + cySign * hy * vx;
                double py = cxSign * hx * uy + cySign * hy * vy;
                double pz = zc + cxSign * hx * uz + cySign * hy * vz;
                if (pz <= 1e-3)
                {
                    minX = 0;
                    maxX = dstW - 1;
                    minY = 0;
                    maxY = dstH - 1;
                    fullBox = true;
                    break;
                }

                double sxProj = focal * px / pz;
                double syProj = focal * py / pz;
                int ix = (int)Math.Floor((sxProj + hx) / (2.0 * hx) * dstW);
                int iy = (int)Math.Floor((syProj + hy) / (2.0 * hy) * dstH);
                minX = Math.Min(minX, ix);
                maxX = Math.Max(maxX, ix);
                minY = Math.Min(minY, iy);
                maxY = Math.Max(maxY, iy);
            }
        }

        minX = Math.Clamp(minX - 1, 0, dstW - 1);
        maxX = Math.Clamp(maxX + 1, 0, dstW - 1);
        minY = Math.Clamp(minY - 1, 0, dstH - 1);
        maxY = Math.Clamp(maxY + 1, 0, dstH - 1);
        if (minX > maxX || minY > maxY)
            return;

        // Tilt shading + backface dim LUT computed once per frame.
        double facing = Math.Abs(nz);
        double backfaceDim = nz < 0.0 ? 0.84 : 1.0;
        double tiltShade = 0.44 + 0.56 * facing;
        double shade = 1.0 - env * (1.0 - tiltShade * backfaceDim);
        double chromaShade = 0.35 + 0.65 * shade;

        byte* shadeLut = stackalloc byte[256];
        byte* chromaShadeLut = stackalloc byte[256];
        for (int i = 0; i < 256; i++)
        {
            int yShaded = 16 + (int)Math.Round((i - 16) * shade, MidpointRounding.AwayFromZero);
            shadeLut[i] = (byte)Math.Clamp(yShaded, 16, 235);

            int cShaded =
                128 + (int)Math.Round((i - 128) * chromaShade, MidpointRounding.AwayFromZero);
            chromaShadeLut[i] = (byte)Math.Clamp(cShaded, 16, 240);
        }

        bool drawBorder = opts.DrawCardRim && env > 0.02;
        float borderU = (float)(0.004 / hx);
        float borderV = (float)(0.004 / hy);
        float oneMinusBorderU = 1.0f - borderU;
        float oneMinusBorderV = 1.0f - borderV;
        byte borderY = (byte)
            Math.Clamp(
                16 + (int)Math.Round(195.0 * env * shade, MidpointRounding.AwayFromZero),
                16,
                235
            );

        double sign = nz >= 0.0 ? 1.0 : -1.0;
        double inv2hx = sign * zc / (2.0 * hx);
        double inv2hy = sign * zc / (2.0 * hy);
        double sdx = sign * nx;
        double sdy = sign * ny;
        double sd0 = sign * focal * nz;

        double sux = inv2hx * vy + 0.5 * sdx;
        double suy = -inv2hx * vx + 0.5 * sdy;
        double su0 = 0.5 * sd0;

        double svx = -inv2hy * uy + 0.5 * sdx;
        double svy = inv2hy * ux + 0.5 * sdy;
        double sv0 = 0.5 * sd0;

        int dstCw = dims.ChromaWidth;
        int dstCh = dims.ChromaHeight;

        PlaneHomography yHom = BuildPlaneHomography(
            dstW,
            dstH,
            hx,
            hy,
            sdx,
            sdy,
            sd0,
            sux,
            suy,
            su0,
            svx,
            svy,
            sv0
        );
        PlaneHomography cHom = BuildPlaneHomography(
            dstCw,
            dstCh,
            hx,
            hy,
            sdx,
            sdy,
            sd0,
            sux,
            suy,
            su0,
            svx,
            svy,
            sv0
        );

        fixed (byte* srcPtr = srcYuv420)
        fixed (byte* dstPtr = dstYuv420)
        {
            byte* srcY = srcPtr;
            byte* srcU = srcPtr + yBytes;
            byte* srcV = srcU + cBytes;

            byte* dstY = dstPtr;
            byte* dstU = dstPtr + yBytes;
            byte* dstV = dstU + cBytes;

            int ySpan = maxY - minY + 1;
            int yStrips =
                ySpan >= 128 && Environment.ProcessorCount > 1
                    ? Math.Min(Environment.ProcessorCount, 8)
                    : 1;

            if (yStrips == 1)
            {
                RenderSpinLumaRows(
                    srcY,
                    dstY,
                    shadeLut,
                    dstW,
                    dstH,
                    minX,
                    maxX,
                    minY,
                    maxY,
                    yHom,
                    drawBorder,
                    borderU,
                    oneMinusBorderU,
                    borderV,
                    oneMinusBorderV,
                    borderY
                );
            }
            else
            {
                nint srcYAddr = (nint)srcY;
                nint dstYAddr = (nint)dstY;
                nint shadeLutAddr = (nint)shadeLut;
                int rowsPerStrip = (ySpan + yStrips - 1) / yStrips;
                Parallel.For(0, yStrips, s =>
                {
                    int rowStart = minY + s * rowsPerStrip;
                    if (rowStart > maxY)
                        return;
                    int rowEnd = Math.Min(maxY, rowStart + rowsPerStrip - 1);
                    RenderSpinLumaRows(
                        (byte*)srcYAddr,
                        (byte*)dstYAddr,
                        (byte*)shadeLutAddr,
                        dstW,
                        dstH,
                        minX,
                        maxX,
                        rowStart,
                        rowEnd,
                        yHom,
                        drawBorder,
                        borderU,
                        oneMinusBorderU,
                        borderV,
                        oneMinusBorderV,
                        borderY
                    );
                });
            }

            int cMinX = Math.Clamp(minX / 2 - 1, 0, dstCw - 1);
            int cMaxX = Math.Clamp(maxX / 2 + 1, 0, dstCw - 1);
            int cMinY = Math.Clamp(minY / 2 - 1, 0, dstCh - 1);
            int cMaxY = Math.Clamp(maxY / 2 + 1, 0, dstCh - 1);

            int cSpan = cMaxY - cMinY + 1;
            int cStrips =
                cSpan >= 128 && Environment.ProcessorCount > 1
                    ? Math.Min(Environment.ProcessorCount, 8)
                    : 1;

            if (cStrips == 1)
            {
                RenderSpinChromaRows(
                    srcU,
                    srcV,
                    dstU,
                    dstV,
                    chromaShadeLut,
                    dstCw,
                    dstCh,
                    cMinX,
                    cMaxX,
                    cMinY,
                    cMaxY,
                    cHom,
                    drawBorder,
                    borderU,
                    oneMinusBorderU,
                    borderV,
                    oneMinusBorderV
                );
            }
            else
            {
                nint srcUAddr = (nint)srcU;
                nint srcVAddr = (nint)srcV;
                nint dstUAddr = (nint)dstU;
                nint dstVAddr = (nint)dstV;
                nint chromaLutAddr = (nint)chromaShadeLut;
                int rowsPerStrip = (cSpan + cStrips - 1) / cStrips;
                Parallel.For(0, cStrips, s =>
                {
                    int rowStart = cMinY + s * rowsPerStrip;
                    if (rowStart > cMaxY)
                        return;
                    int rowEnd = Math.Min(cMaxY, rowStart + rowsPerStrip - 1);
                    RenderSpinChromaRows(
                        (byte*)srcUAddr,
                        (byte*)srcVAddr,
                        (byte*)dstUAddr,
                        (byte*)dstVAddr,
                        (byte*)chromaLutAddr,
                        dstCw,
                        dstCh,
                        cMinX,
                        cMaxX,
                        rowStart,
                        rowEnd,
                        cHom,
                        drawBorder,
                        borderU,
                        oneMinusBorderU,
                        borderV,
                        oneMinusBorderV
                    );
                });
            }
        }
    }

    private static unsafe void RenderSpinLumaRows(
        byte* srcY,
        byte* dstY,
        byte* shadeLut,
        int dstW,
        int dstH,
        int minX,
        int maxX,
        int rowStart,
        int rowEnd,
        PlaneHomography yHom,
        bool drawBorder,
        float borderU,
        float oneMinusBorderU,
        float borderV,
        float oneMinusBorderV,
        byte borderY
    )
    {
        float fDstW = dstW;
        float fDstH = dstH;
        int maxSx = dstW - 1;
        int maxSy = dstH - 1;

        for (int dy = rowStart; dy <= rowEnd; dy++)
        {
            float fy = dy;
            float fxMin = minX;
            float den = yHom.Dx * fxMin + yHom.Dy * fy + yHom.D0;
            float numU = yHom.Ux * fxMin + yHom.Uy * fy + yHom.U0;
            float numV = yHom.Vx * fxMin + yHom.Vy * fy + yHom.V0;
            byte* dstRow = dstY + dy * dstW;

            for (int dx = minX; dx <= maxX; dx++)
            {
                if (den > 1e-6f && numU >= 0.0f && numU < den && numV >= 0.0f && numV < den)
                {
                    float invDen = 1.0f / den;
                    float u = numU * invDen;
                    float v = numV * invDen;
                    if (
                        drawBorder
                        && (
                            u < borderU || u > oneMinusBorderU || v < borderV || v > oneMinusBorderV
                        )
                    )
                    {
                        dstRow[dx] = borderY;
                    }
                    else
                    {
                        int sx = (int)(u * fDstW);
                        int sy = (int)(v * fDstH);
                        if (sx > maxSx)
                            sx = maxSx;
                        if (sy > maxSy)
                            sy = maxSy;
                        dstRow[dx] = shadeLut[srcY[sy * dstW + sx]];
                    }
                }

                den += yHom.Dx;
                numU += yHom.Ux;
                numV += yHom.Vx;
            }
        }
    }

    private static unsafe void RenderSpinChromaRows(
        byte* srcU,
        byte* srcV,
        byte* dstU,
        byte* dstV,
        byte* chromaShadeLut,
        int dstCw,
        int dstCh,
        int cMinX,
        int cMaxX,
        int rowStart,
        int rowEnd,
        PlaneHomography cHom,
        bool drawBorder,
        float borderU,
        float oneMinusBorderU,
        float borderV,
        float oneMinusBorderV
    )
    {
        float fDstCw = dstCw;
        float fDstCh = dstCh;
        int maxCx = dstCw - 1;
        int maxCy = dstCh - 1;

        for (int dy = rowStart; dy <= rowEnd; dy++)
        {
            float fy = dy;
            float fxMin = cMinX;
            float den = cHom.Dx * fxMin + cHom.Dy * fy + cHom.D0;
            float numU = cHom.Ux * fxMin + cHom.Uy * fy + cHom.U0;
            float numV = cHom.Vx * fxMin + cHom.Vy * fy + cHom.V0;
            byte* dstURow = dstU + dy * dstCw;
            byte* dstVRow = dstV + dy * dstCw;

            for (int dx = cMinX; dx <= cMaxX; dx++)
            {
                if (den > 1e-6f && numU >= 0.0f && numU < den && numV >= 0.0f && numV < den)
                {
                    float invDen = 1.0f / den;
                    float u = numU * invDen;
                    float v = numV * invDen;
                    if (
                        !drawBorder
                        || (
                            u >= borderU
                            && u <= oneMinusBorderU
                            && v >= borderV
                            && v <= oneMinusBorderV
                        )
                    )
                    {
                        int sx = (int)(u * fDstCw);
                        int sy = (int)(v * fDstCh);
                        if (sx > maxCx)
                            sx = maxCx;
                        if (sy > maxCy)
                            sy = maxCy;
                        int srcIdx = sy * dstCw + sx;
                        dstURow[dx] = chromaShadeLut[srcU[srcIdx]];
                        dstVRow[dx] = chromaShadeLut[srcV[srcIdx]];
                    }
                }

                den += cHom.Dx;
                numU += cHom.Ux;
                numV += cHom.Vx;
            }
        }
    }

    private static PlaneHomography BuildPlaneHomography(
        int planeW,
        int planeH,
        double hx,
        double hy,
        double sdx,
        double sdy,
        double sd0,
        double sux,
        double suy,
        double su0,
        double svx,
        double svy,
        double sv0
    )
    {
        double stepX = (2.0 * hx) / planeW;
        double stepY = (2.0 * hy) / planeH;
        double sxBase = 0.5 * stepX - hx;
        double syBase = 0.5 * stepY - hy;
        return new PlaneHomography(
            (float)(sdx * stepX),
            (float)(sdy * stepY),
            (float)(sdx * sxBase + sdy * syBase + sd0),
            (float)(sux * stepX),
            (float)(suy * stepY),
            (float)(sux * sxBase + suy * syBase + su0),
            (float)(svx * stepX),
            (float)(svy * stepY),
            (float)(svx * sxBase + svy * syBase + sv0)
        );
    }
}
