using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SlabCam.Effects;

namespace SlabCam.Services;

/// <summary>
/// Geometry helpers and Skia-backed downscaler that converts any cropped image into a 128x128 RGB ObamifyTarget.
/// </summary>
public static class TargetImageProcessor
{
    public static Rect ComputeInitialSquareCrop(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return default;

        double side = Math.Min(pixelWidth, pixelHeight);
        double x = (pixelWidth - side) * 0.5;
        double y = (pixelHeight - side) * 0.5;
        return new Rect(x, y, side, side);
    }

    public static Rect ClampSquareCrop(
        Rect rect,
        int pixelWidth,
        int pixelHeight,
        double minSide = 16.0
    )
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return default;

        double maxSide = Math.Min(pixelWidth, pixelHeight);
        double effectiveMin = Math.Min(minSide, maxSide);
        double side = Math.Clamp(Math.Max(rect.Width, rect.Height), effectiveMin, maxSide);
        if (!double.IsFinite(side))
            side = maxSide;

        double x = double.IsFinite(rect.X) ? Math.Clamp(rect.X, 0.0, pixelWidth - side) : 0.0;
        double y = double.IsFinite(rect.Y) ? Math.Clamp(rect.Y, 0.0, pixelHeight - side) : 0.0;
        return new Rect(x, y, side, side);
    }

    public static unsafe ObamifyTarget BuildTarget(
        Bitmap source,
        Rect cropRectPx,
        int targetSize = 128
    )
    {
        Rect crop = ClampSquareCrop(cropRectPx, source.PixelSize.Width, source.PixelSize.Height);
        if (crop.Width <= 0 || crop.Height <= 0)
            throw new InvalidOperationException("Source image has invalid dimensions.");

        using var rtb = new RenderTargetBitmap(
            new PixelSize(targetSize, targetSize),
            new Vector(96, 96)
        );
        using (DrawingContext ctx = rtb.CreateDrawingContext())
        {
            ctx.FillRectangle(Brushes.Black, new Rect(0, 0, targetSize, targetSize));
            ctx.DrawImage(source, crop, new Rect(0, 0, targetSize, targetSize));
        }

        using var ms = new MemoryStream();
        rtb.Save(ms, PngBitmapEncoderOptions.Default);
        ms.Position = 0;

        using WriteableBitmap decoded = WriteableBitmap.Decode(ms);
        using ILockedFramebuffer fb = decoded.Lock();
        bool isRgba = fb.Format == PixelFormat.Rgba8888;
        byte[] rgb = new byte[targetSize * targetSize * 3];

        for (int y = 0; y < targetSize; y++)
        {
            byte* row = (byte*)fb.Address + y * fb.RowBytes;
            int dstRow = y * targetSize * 3;
            for (int x = 0; x < targetSize; x++)
            {
                int sx = x * 4;
                int dx = dstRow + x * 3;
                if (isRgba)
                {
                    rgb[dx] = row[sx];
                    rgb[dx + 1] = row[sx + 1];
                    rgb[dx + 2] = row[sx + 2];
                }
                else
                {
                    rgb[dx] = row[sx + 2];
                    rgb[dx + 1] = row[sx + 1];
                    rgb[dx + 2] = row[sx];
                }
            }
        }

        return ObamifyAssets.CreateCustomTarget(targetSize, rgb);
    }
}
