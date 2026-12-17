using SlabCam.Models;
using SlabCam.Vision;

namespace SlabCam.Effects;

/// <summary>Drawing straight into I420 frames, for overlays that are too small to need a canvas.</summary>
internal static class I420Drawing
{
    public readonly record struct Color(byte Y, byte U, byte V)
    {
        public static Color Black => new(16, 128, 128);
        public static Color White => new(235, 128, 128);
        public static Color Green => new(145, 54, 34);
        public static Color Yellow => new(210, 16, 146);
    }

    /// <summary>
    /// Draws pixel art: '#' is black, 'W' white, anything else transparent. The sprite point
    /// (<paramref name="anchorX"/>, <paramref name="anchorY"/>) lands on (<paramref name="x"/>,
    /// <paramref name="y"/>) in frame pixels; each sprite pixel is <paramref name="pixel"/> wide,
    /// and the sprite is rotated by <paramref name="angle"/> radians around the anchor.
    /// </summary>
    public static void DrawSprite(
        Span<byte> i420,
        FrameDimensions dims,
        string[] rows,
        float anchorX,
        float anchorY,
        float x,
        float y,
        float pixel,
        float angle
    )
    {
        int width = rows[0].Length;
        int height = rows.Length;
        float cos = MathF.Cos(angle);
        float sin = MathF.Sin(angle);
        float reach = pixel * (MathF.Abs(anchorX) + width + MathF.Abs(anchorY) + height);

        char At(float px, float py)
        {
            float dx = px - x;
            float dy = py - y;
            int sx = (int)MathF.Floor((dx * cos + dy * sin) / pixel + anchorX);
            int sy = (int)MathF.Floor((-dx * sin + dy * cos) / pixel + anchorY);
            return sx >= 0 && sx < width && sy >= 0 && sy < height ? rows[sy][sx] : ' ';
        }

        int x0 = Math.Max(0, (int)(x - reach));
        int x1 = Math.Min(dims.Width, (int)(x + reach) + 1);
        int y0 = Math.Max(0, (int)(y - reach));
        int y1 = Math.Min(dims.Height, (int)(y + reach) + 1);
        for (int py = y0; py < y1; py++)
        {
            for (int px = x0; px < x1; px++)
            {
                char c = At(px + 0.5f, py + 0.5f);
                if (c is '#' or 'W')
                    i420[py * dims.Width + px] = c == '#' ? Color.Black.Y : Color.White.Y;
            }
        }

        Span<byte> u = i420.Slice(dims.YPlaneLength, dims.ChromaPlaneLength);
        Span<byte> v = i420.Slice(
            dims.YPlaneLength + dims.ChromaPlaneLength,
            dims.ChromaPlaneLength
        );
        for (int cy = y0 / 2; cy < (y1 + 1) / 2 && cy < dims.ChromaHeight; cy++)
        {
            for (int cx = x0 / 2; cx < (x1 + 1) / 2 && cx < dims.ChromaWidth; cx++)
            {
                if (At(cx * 2 + 1f, cy * 2 + 1f) is '#' or 'W')
                {
                    u[cy * dims.ChromaWidth + cx] = 128;
                    v[cy * dims.ChromaWidth + cx] = 128;
                }
            }
        }
    }

    public static void DrawBox(
        Span<byte> i420,
        FrameDimensions dims,
        NormRect box,
        Color color,
        int thickness = 4
    )
    {
        int x0 = Math.Clamp((int)(box.X * dims.Width), 0, dims.Width - 1) & ~1;
        int y0 = Math.Clamp((int)(box.Y * dims.Height), 0, dims.Height - 1) & ~1;
        int x1 = Math.Clamp((int)((box.X + box.W) * dims.Width), 0, dims.Width - 1) & ~1;
        int y1 = Math.Clamp((int)((box.Y + box.H) * dims.Height), 0, dims.Height - 1) & ~1;
        FillRect(i420, dims, x0, y0, x1 + thickness, y0 + thickness, color);
        FillRect(i420, dims, x0, y1, x1 + thickness, y1 + thickness, color);
        FillRect(i420, dims, x0, y0, x0 + thickness, y1, color);
        FillRect(i420, dims, x1, y0, x1 + thickness, y1, color);
    }

    public static void FillRect(
        Span<byte> i420,
        FrameDimensions dims,
        int x0,
        int y0,
        int x1,
        int y1,
        Color color
    )
    {
        x0 = Math.Clamp(x0, 0, dims.Width);
        x1 = Math.Clamp(x1, 0, dims.Width);
        y0 = Math.Clamp(y0, 0, dims.Height);
        y1 = Math.Clamp(y1, 0, dims.Height);
        for (int y = y0; y < y1; y++)
            i420.Slice(y * dims.Width + x0, Math.Max(0, x1 - x0)).Fill(color.Y);

        Span<byte> u = i420.Slice(dims.YPlaneLength, dims.ChromaPlaneLength);
        Span<byte> v = i420.Slice(
            dims.YPlaneLength + dims.ChromaPlaneLength,
            dims.ChromaPlaneLength
        );
        int cw = Math.Max(0, x1 / 2 - x0 / 2);
        for (int cy = y0 / 2; cy < y1 / 2; cy++)
        {
            u.Slice(cy * dims.ChromaWidth + x0 / 2, cw).Fill(color.U);
            v.Slice(cy * dims.ChromaWidth + x0 / 2, cw).Fill(color.V);
        }
    }

    public static byte SampleBilinear(
        ReadOnlySpan<byte> plane,
        int width,
        int height,
        float x,
        float y
    )
    {
        x = Math.Clamp(x, 0, width - 1.001f);
        y = Math.Clamp(y, 0, height - 1.001f);
        int ix = (int)x;
        int iy = (int)y;
        float fx = x - ix;
        float fy = y - iy;
        int i = iy * width + ix;
        float top = plane[i] + (plane[i + 1] - plane[i]) * fx;
        float bottom = plane[i + width] + (plane[i + width + 1] - plane[i + width]) * fx;
        return (byte)(top + (bottom - top) * fy + 0.5f);
    }
}
