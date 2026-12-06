using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Processing;

namespace SlabCam.Cli;

public static class ObamifyDemoRunner
{
    public static int Run(string outDir)
    {
        AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .UseSkia()
            .WithInterFont()
            .SetupWithoutStarting();

        string framesDir = Path.Combine(outDir, "frames");
        Directory.CreateDirectory(framesDir);

        ObamifyOptions options = ObamifyOptions.Default;
        ObamifyTarget target = ObamifyAssets.GetTarget(options.GridSize);

        // 1080p solver & morph render benchmark.
        var benchDims = new FrameDimensions(1920, 1080);
        byte[] benchSrc = MakeWebcamTestSceneYuv420(benchDims);
        byte[] benchDst = new byte[benchDims.Yuv420Length];

        // Warm-up JIT.
        ObamifySolver.SampleYuv420Grid(
            benchSrc,
            benchDims,
            options.GridSize,
            out byte[] warmRgb,
            out byte[] warmYuv
        );
        int[] warmAssign = ObamifySolver.SolveGenetic(warmRgb, target, options);
        var warmSim = new ObamifyMorphSim(
            benchDims,
            options.GridSize,
            warmYuv,
            warmAssign,
            options
        );
        warmSim.Advance(1.0 / 30.0);
        warmSim.RenderYuv420(benchDst);

        long solveStart = Stopwatch.GetTimestamp();
        ObamifySolver.SampleYuv420Grid(
            benchSrc,
            benchDims,
            options.GridSize,
            out byte[] srcRgb,
            out byte[] srcYuv
        );
        int[] assignments = ObamifySolver.SolveGenetic(srcRgb, target, options);
        double solveMs = Stopwatch.GetElapsedTime(solveStart).TotalMilliseconds;

        Console.WriteLine(
            $"SlabCam.Effects Obamify benchmark (Grid={options.GridSize}x{options.GridSize}, 1920x1080):"
        );
        Console.WriteLine($"  Sample + SolveGenetic: {solveMs:F1} ms");

        var benchSim = new ObamifyMorphSim(
            benchDims,
            options.GridSize,
            srcYuv,
            assignments,
            options
        );
        double totalRenderMs = 0.0;
        double minRenderMs = double.MaxValue;
        double maxRenderMs = 0.0;
        const int benchFrames = 60;
        for (int i = 0; i < benchFrames; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            benchSim.Advance(1.0 / 30.0);
            benchSim.RenderYuv420(benchDst);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            totalRenderMs += ms;
            minRenderMs = Math.Min(minRenderMs, ms);
            maxRenderMs = Math.Max(maxRenderMs, ms);
        }

        double avgMs = totalRenderMs / benchFrames;
        double fps = avgMs > 0 ? 1000.0 / avgMs : 0;
        Console.WriteLine(
            $"  Morph + Render (60f):  avg={avgMs:F2} ms/frame  (min={minRenderMs:F2}, max={maxRenderMs:F2})  => ~{fps:F1} fps max"
        );

        // Render 1280x720 animation frames (30 fps x 3.6s = 108 frames) & contact sheet.
        var sampleDims = new FrameDimensions(1280, 720);
        byte[] sampleSrc = MakeWebcamTestSceneYuv420(sampleDims);
        byte[] sampleDst = new byte[sampleDims.Yuv420Length];
        ObamifySolver.SampleYuv420Grid(
            sampleSrc,
            sampleDims,
            options.GridSize,
            out byte[] sampleRgb,
            out byte[] sampleYuv
        );
        int[] sampleAssignments = ObamifySolver.SolveGenetic(sampleRgb, target, options);
        var sim = new ObamifyMorphSim(
            sampleDims,
            options.GridSize,
            sampleYuv,
            sampleAssignments,
            options
        );

        var converter = new FrameProcessor();
        const int totalFrames = 108;
        const int tileW = 400;
        const int tileH = 225;
        const int cols = 4;
        const int rows = 3;
        const int pad = 16;
        int sheetW = cols * tileW + (cols + 1) * pad;
        int sheetH = rows * tileH + (rows + 1) * pad;

        int[] sheetFrameIndices = [0, 8, 16, 24, 34, 44, 54, 64, 74, 84, 96, 107];
        var sheetSet = new HashSet<int>(sheetFrameIndices);
        var sheetOrder = new Dictionary<int, int>();
        for (int i = 0; i < sheetFrameIndices.Length; i++)
            sheetOrder[sheetFrameIndices[i]] = i;

        byte[] animBgra = new byte[640 * 360 * 4];
        byte[] thumbBgra = new byte[tileW * tileH * 4];
        var speedSamples = new List<string>();

        using var sheet = new RenderTargetBitmap(new PixelSize(sheetW, sheetH), new Vector(96, 96));
        using (DrawingContext ctx = sheet.CreateDrawingContext())
        {
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(18, 18, 22)),
                new Rect(0, 0, sheetW, sheetH)
            );
            var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
            var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(80, 80, 92)), 1);
            var labelBg = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0));
            var labelFg = new SolidColorBrush(Color.FromRgb(255, 220, 90));

            for (int f = 0; f < totalFrames; f++)
            {
                if (f == 0)
                {
                    Buffer.BlockCopy(sampleSrc, 0, sampleDst, 0, sampleSrc.Length);
                }
                else
                {
                    sim.Advance(1.0 / 30.0);
                    sim.RenderYuv420(sampleDst);
                }

                if (f is 15 or 30 or 45 or 60 or 75 or 90 or 105)
                    speedSamples.Add($"t={f / 30.0:F1}s:{sim.ComputeMeanSpeed():F2}");

                FrameDimensions animSize = converter.Yuv420ToBgra32(
                    sampleDst,
                    sampleDims,
                    animBgra,
                    false,
                    false,
                    640
                );
                using WriteableBitmap frameBmp = CreateBitmapFromBgra(animBgra, animSize);
                frameBmp.Save(
                    Path.Combine(framesDir, $"frame_{f:D3}.png"),
                    PngBitmapEncoderOptions.Default
                );

                if (sheetSet.Contains(f))
                {
                    int slot = sheetOrder[f];
                    FrameDimensions thumbSize = converter.Yuv420ToBgra32(
                        sampleDst,
                        sampleDims,
                        thumbBgra,
                        false,
                        false,
                        tileW
                    );
                    using WriteableBitmap tileBmp = CreateBitmapFromBgra(thumbBgra, thumbSize);

                    int col = slot % cols;
                    int row = slot / cols;
                    double ox = pad + col * (tileW + pad);
                    double oy = pad + row * (tileH + pad);
                    var tileRect = new Rect(ox, oy, tileW, tileH);

                    ctx.DrawImage(
                        tileBmp,
                        new Rect(0, 0, thumbSize.Width, thumbSize.Height),
                        tileRect
                    );
                    ctx.DrawRectangle(null, borderPen, tileRect);

                    double sec = f / 30.0;
                    ctx.FillRectangle(labelBg, new Rect(ox + 6, oy + 6, 170, 22));
                    var labelText = new FormattedText(
                        $"t={sec:F2}s  age={sim.Age}",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        13,
                        labelFg
                    );
                    ctx.DrawText(labelText, new Point(ox + 12, oy + 9));
                }
            }
        }

        Console.WriteLine($"  Mean speed curve: {string.Join("  ", speedSamples)}");

        string sheetPath = Path.Combine(outDir, "obamify-contact-sheet.png");
        sheet.Save(sheetPath, PngBitmapEncoderOptions.Default);
        Console.WriteLine($"Saved contact sheet: {sheetPath}");
        Console.WriteLine($"Saved {totalFrames} frames under: {framesDir}");
        return 0;
    }

    private static WriteableBitmap CreateBitmapFromBgra(byte[] bgra, FrameDimensions dims)
    {
        var bmp = new WriteableBitmap(
            new PixelSize(dims.Width, dims.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque
        );
        using ILockedFramebuffer fb = bmp.Lock();
        int rowBytes = dims.Width * 4;
        for (int y = 0; y < dims.Height; y++)
            Marshal.Copy(bgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
        return bmp;
    }

    private static unsafe byte[] MakeWebcamTestSceneYuv420(FrameDimensions dims)
    {
        int w = dims.Width;
        int h = dims.Height;

        using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        using (DrawingContext ctx = rtb.CreateDrawingContext())
        {
            // Natural webcam framing: softly lit warm interior + textured backdrop + medium close-up portrait.
            var bg = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(168, 152, 138), 0.0),
                    new GradientStop(Color.FromRgb(118, 126, 134), 0.5),
                    new GradientStop(Color.FromRgb(64, 58, 56), 1.0),
                ],
            };
            ctx.FillRectangle(bg, new Rect(0, 0, w, h));

            // Soft backlit wall glow and subtle room detail across background.
            var glowGrad = new RadialGradientBrush
            {
                Center = new RelativePoint(0.28, 0.30, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.28, 0.30, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(145, 232, 224, 210), 0.0),
                    new GradientStop(Color.FromArgb(0, 232, 224, 210), 1.0),
                ],
            };
            ctx.FillRectangle(glowGrad, new Rect(0, 0, w, h));

            ctx.FillRectangle(
                new SolidColorBrush(Color.FromArgb(120, 82, 54, 42)),
                new Rect(w * 0.76, h * 0.14, w * 0.18, h * 0.72)
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromArgb(140, 156, 72, 58)),
                new Rect(w * 0.78, h * 0.20, w * 0.06, h * 0.22)
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromArgb(140, 62, 92, 124)),
                new Rect(w * 0.85, h * 0.22, w * 0.06, h * 0.20)
            );

            // Medium close-up blazer shoulders & bright shirt collar.
            var blazerGrad = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.2, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.8, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(42, 48, 64), 0.0),
                    new GradientStop(Color.FromRgb(22, 26, 36), 1.0),
                ],
            };
            ctx.DrawEllipse(blazerGrad, null, new Point(w * 0.5, h * 1.02), w * 0.36, h * 0.42);
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(234, 238, 244)),
                new Rect(w * 0.42, h * 0.64, w * 0.16, h * 0.28)
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(166, 118, 92)),
                new Rect(w * 0.455, h * 0.54, w * 0.09, h * 0.14)
            );

            // Close portrait head filling center ~30% width with warm skin + highlight + dark eyes/hair.
            var skinGrad = new RadialGradientBrush
            {
                Center = new RelativePoint(0.42, 0.36, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.42, 0.36, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(224, 174, 138), 0.0),
                    new GradientStop(Color.FromRgb(182, 128, 94), 0.58),
                    new GradientStop(Color.FromRgb(122, 78, 56), 1.0),
                ],
            };
            ctx.DrawEllipse(skinGrad, null, new Point(w * 0.5, h * 0.40), w * 0.145, h * 0.255);
            ctx.DrawEllipse(
                new SolidColorBrush(Color.FromRgb(28, 24, 24)),
                null,
                new Point(w * 0.5, h * 0.18),
                w * 0.135,
                h * 0.095
            );
            ctx.DrawEllipse(
                new SolidColorBrush(Color.FromRgb(42, 32, 28)),
                null,
                new Point(w * 0.445, h * 0.38),
                w * 0.022,
                h * 0.015
            );
            ctx.DrawEllipse(
                new SolidColorBrush(Color.FromRgb(42, 32, 28)),
                null,
                new Point(w * 0.555, h * 0.38),
                w * 0.022,
                h * 0.015
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(242, 236, 232)),
                new Rect(w * 0.45, h * 0.50, w * 0.10, h * 0.032)
            );

            var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
            var title = new FormattedText(
                "SLABCAM",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                Math.Max(18, h / 16.0),
                new SolidColorBrush(Color.FromRgb(240, 206, 64))
            );
            ctx.DrawText(title, new Point(w * 0.06, h * 0.78));
        }

        using var ms = new MemoryStream();
        rtb.Save(ms, PngBitmapEncoderOptions.Default);
        ms.Position = 0;
        var decoded = WriteableBitmap.Decode(ms);
        byte[] bgra = new byte[w * h * 4];
        using (ILockedFramebuffer fb = decoded.Lock())
        {
            int rowBytes = w * 4;
            for (int y = 0; y < h; y++)
                Marshal.Copy(fb.Address + y * fb.RowBytes, bgra, y * rowBytes, rowBytes);
        }

        byte[] yuv = new byte[dims.Yuv420Length];
        int cw = dims.ChromaWidth;
        int ch = dims.ChromaHeight;
        fixed (byte* srcPtr = bgra)
        fixed (byte* dstPtr = yuv)
        {
            byte* yPlane = dstPtr;
            byte* uPlane = dstPtr + dims.YPlaneLength;
            byte* vPlane = uPlane + dims.ChromaPlaneLength;

            for (int y = 0; y < h; y++)
            {
                uint* rgb = (uint*)(srcPtr + y * w * 4);
                byte* yRow = yPlane + y * w;
                for (int x = 0; x < w; x++)
                {
                    uint px = rgb[x];
                    int r = (int)((px >> 16) & 0xFF);
                    int g = (int)((px >> 8) & 0xFF);
                    int b = (int)(px & 0xFF);
                    int yv = 16 + ((66 * r + 129 * g + 25 * b + 128) >> 8);
                    yRow[x] = (byte)Math.Clamp(yv, 16, 235);
                }
            }

            for (int cy = 0; cy < ch; cy++)
            {
                uint* rgb0 = (uint*)(srcPtr + (cy * 2) * w * 4);
                uint* rgb1 = (uint*)(srcPtr + (cy * 2 + 1) * w * 4);
                byte* uRow = uPlane + cy * cw;
                byte* vRow = vPlane + cy * cw;
                for (int cx = 0; cx < cw; cx++)
                {
                    int sx = cx * 2;
                    uint p00 = rgb0[sx],
                        p01 = rgb0[sx + 1],
                        p10 = rgb1[sx],
                        p11 = rgb1[sx + 1];
                    int r =
                        (int)(
                            ((p00 >> 16) & 0xFF)
                            + ((p01 >> 16) & 0xFF)
                            + ((p10 >> 16) & 0xFF)
                            + ((p11 >> 16) & 0xFF)
                        ) / 4;
                    int g =
                        (int)(
                            ((p00 >> 8) & 0xFF)
                            + ((p01 >> 8) & 0xFF)
                            + ((p10 >> 8) & 0xFF)
                            + ((p11 >> 8) & 0xFF)
                        ) / 4;
                    int b = (int)((p00 & 0xFF) + (p01 & 0xFF) + (p10 & 0xFF) + (p11 & 0xFF)) / 4;
                    int uv = 128 + ((-38 * r - 74 * g + 112 * b + 128) >> 8);
                    int vv = 128 + ((112 * r - 94 * g - 18 * b + 128) >> 8);
                    uRow[cx] = (byte)Math.Clamp(uv, 16, 240);
                    vRow[cx] = (byte)Math.Clamp(vv, 16, 240);
                }
            }
        }

        return yuv;
    }
}
