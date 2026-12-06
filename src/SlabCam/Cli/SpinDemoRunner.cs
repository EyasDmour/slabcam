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

public static class SpinDemoRunner
{
    private readonly record struct BenchCase(string Label, int Width, int Height);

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

        BenchCase[] cases =
        [
            new("1920x1080", 1920, 1080),
            new("2560x1440", 2560, 1440),
            new("3840x2160", 3840, 2160),
        ];

        Console.WriteLine("SlabCam.Effects SpinMath CPU benchmark (30 spin steps per case):");
        foreach (BenchCase bc in cases)
        {
            var dims = new FrameDimensions(bc.Width, bc.Height);
            byte[] src = MakeTestPatternYuv420(dims);
            byte[] dst = new byte[dims.Yuv420Length];

            // JIT & cache warm-up.
            SpinMath.RenderSpinYuv420(src, dst, dims, 0.35, 0.65, 0.70, 0.30, SpinOptions.Default);

            double totalMs = 0.0;
            double minMs = double.MaxValue;
            double maxMs = 0.0;
            const int steps = 30;
            for (int i = 0; i < steps; i++)
            {
                double progress = 0.05 + 0.90 * ((double)i / (steps - 1));
                long start = Stopwatch.GetTimestamp();
                SpinMath.RenderSpinYuv420(
                    src,
                    dst,
                    dims,
                    progress,
                    0.65,
                    0.70,
                    0.30,
                    SpinOptions.Default
                );
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                totalMs += ms;
                minMs = Math.Min(minMs, ms);
                maxMs = Math.Max(maxMs, ms);
            }

            double avgMs = totalMs / steps;
            double fps = avgMs > 0 ? 1000.0 / avgMs : 0;
            Console.WriteLine(
                $"  {bc.Label, -12} avg={avgMs, 5:F2} ms/frame  (min={minMs, 5:F2}, max={maxMs, 5:F2})  => ~{fps, 5:F1} fps max"
            );
        }

        // Contact sheet (4x3 grid of 1280x720 rendered thumbnails).
        var sampleDims = new FrameDimensions(1280, 720);
        byte[] sampleSrc = MakeTestPatternYuv420(sampleDims);
        byte[] sampleDst = new byte[sampleDims.Yuv420Length];
        var converter = new FrameProcessor();

        double[] sheetTimes =
        [
            0.00,
            0.08,
            0.16,
            0.25,
            0.34,
            0.42,
            0.50,
            0.58,
            0.67,
            0.76,
            0.88,
            1.00,
        ];
        const int tileW = 400;
        const int tileH = 225;
        const int cols = 4;
        const int rows = 3;
        const int pad = 16;
        int sheetW = cols * tileW + (cols + 1) * pad;
        int sheetH = rows * tileH + (rows + 1) * pad;

        byte[] thumbBgra = new byte[tileW * tileH * 4];
        using (
            var sheet = new RenderTargetBitmap(new PixelSize(sheetW, sheetH), new Vector(96, 96))
        )
        {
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

                for (int i = 0; i < sheetTimes.Length; i++)
                {
                    double t = sheetTimes[i];
                    SpinMath.RenderSpinYuv420(
                        sampleSrc,
                        sampleDst,
                        sampleDims,
                        t,
                        0.65,
                        0.70,
                        0.30,
                        SpinOptions.Default
                    );
                    FrameDimensions thumbSize = converter.Yuv420ToBgra32(
                        sampleDst,
                        sampleDims,
                        thumbBgra,
                        false,
                        false,
                        tileW
                    );
                    using WriteableBitmap tileBmp = CreateBitmapFromBgra(thumbBgra, thumbSize);

                    int col = i % cols;
                    int row = i / cols;
                    double ox = pad + col * (tileW + pad);
                    double oy = pad + row * (tileH + pad);
                    var tileRect = new Rect(ox, oy, tileW, tileH);

                    ctx.DrawImage(
                        tileBmp,
                        new Rect(0, 0, thumbSize.Width, thumbSize.Height),
                        tileRect
                    );
                    ctx.DrawRectangle(null, borderPen, tileRect);

                    double sc = SpinMath.ScaleAt(t);
                    double deg = SpinMath.AngleAt(t) * 180.0 / Math.PI;
                    ctx.FillRectangle(labelBg, new Rect(ox + 6, oy + 6, 200, 22));
                    var labelText = new FormattedText(
                        $"t={t:F2}  {sc:F2}x  {deg:F0}°",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        13,
                        labelFg
                    );
                    ctx.DrawText(labelText, new Point(ox + 12, oy + 9));
                }
            }

            string sheetPath = Path.Combine(outDir, "spin-contact-sheet.png");
            sheet.Save(sheetPath, PngBitmapEncoderOptions.Default);
            Console.WriteLine($"Saved contact sheet: {sheetPath}");
        }

        const int totalFrames = 51;
        byte[] animBgra = new byte[640 * 360 * 4];
        for (int f = 0; f < totalFrames; f++)
        {
            double t = (double)f / (totalFrames - 1);
            SpinMath.RenderSpinYuv420(
                sampleSrc,
                sampleDst,
                sampleDims,
                t,
                0.65,
                0.70,
                0.30,
                SpinOptions.Default
            );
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
        }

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

    private static unsafe byte[] MakeTestPatternYuv420(FrameDimensions dims)
    {
        int w = dims.Width;
        int h = dims.Height;

        using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        using (DrawingContext ctx = rtb.CreateDrawingContext())
        {
            var bg = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(24, 52, 118), 0.0),
                    new GradientStop(Color.FromRgb(20, 116, 118), 0.5),
                    new GradientStop(Color.FromRgb(148, 56, 36), 1.0),
                ],
            };
            ctx.FillRectangle(bg, new Rect(0, 0, w, h));

            var gridPen = new Pen(
                new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                Math.Max(1, w / 480.0)
            );
            for (int gx = 1; gx < 6; gx++)
                ctx.DrawLine(gridPen, new Point(gx * w / 6.0, 0), new Point(gx * w / 6.0, h));
            for (int gy = 1; gy < 4; gy++)
                ctx.DrawLine(gridPen, new Point(0, gy * h / 4.0), new Point(w, gy * h / 4.0));

            double pad = Math.Max(12, w / 28.0);
            double box = Math.Max(36, Math.Min(w, h) / 7.0);
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(244, 67, 54)),
                new Rect(pad, pad, box, box)
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(76, 175, 80)),
                new Rect(w - pad - box, pad, box, box)
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(255, 214, 10)),
                new Rect(pad, h - pad - box, box, box)
            );
            ctx.FillRectangle(
                new SolidColorBrush(Color.FromRgb(33, 150, 243)),
                new Rect(w - pad - box, h - pad - box, box, box)
            );

            var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
            var title = new FormattedText(
                "SLABCAM 3D",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                Math.Max(18, h / 11.0),
                Brushes.White
            );
            ctx.DrawText(title, new Point((w - title.Width) * 0.5, (h - title.Height) * 0.5));

            var edgeBrush = new SolidColorBrush(Color.FromRgb(255, 230, 120));
            double edgeSize = Math.Max(14, h / 22.0);
            var topText = new FormattedText(
                "TOP",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                edgeSize,
                edgeBrush
            );
            var botText = new FormattedText(
                "BOTTOM",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                edgeSize,
                edgeBrush
            );
            var leftText = new FormattedText(
                "LEFT",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                edgeSize,
                edgeBrush
            );
            var rightText = new FormattedText(
                "RIGHT",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                edgeSize,
                edgeBrush
            );

            ctx.DrawText(topText, new Point((w - topText.Width) * 0.5, pad * 0.6));
            ctx.DrawText(
                botText,
                new Point((w - botText.Width) * 0.5, h - botText.Height - pad * 0.6)
            );
            ctx.DrawText(leftText, new Point(pad, (h - leftText.Height) * 0.5));
            ctx.DrawText(
                rightText,
                new Point(w - rightText.Width - pad, (h - rightText.Height) * 0.5)
            );
        }

        // Round-trip through PNG stream? Faster: WriteableBitmap? Wait: RenderTargetBitmap has CopyPixels only on WriteableBitmap,
        // so save to memory stream and decode into WriteableBitmap OR read via Bitmap? Wait: RenderTargetBitmap doesn't expose Lock().
        // Let's write directly into RGBA buffer or CopyPixels? Actually Bitmap has no CopyPixels in Avalonia; saving PNG into MemoryStream
        // and using Frame? No! We can draw pattern pixels directly in C# for zero overhead AND exact crispness, or keep test pattern super fast!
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
