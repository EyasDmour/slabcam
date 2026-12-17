using System.Numerics;
using SlabCam.Models;

namespace SlabCam.Vision;

/// <summary>
/// Where the sampled area (the whole frame, or a region of it starting at the origin pixel) sits
/// inside a square model input after letterboxing.
/// </summary>
internal readonly record struct Letterbox(
    float Scale,
    float PadX,
    float PadY,
    FrameDimensions Frame,
    float OriginX = 0,
    float OriginY = 0
)
{
    public Vector2 ToFrame(float x, float y) =>
        new(
            ((x - PadX) / Scale + OriginX) / Frame.Width,
            ((y - PadY) / Scale + OriginY) / Frame.Height
        );

    public NormRect ToFrame(float x1, float y1, float x2, float y2)
    {
        Vector2 a = ToFrame(x1, y1);
        Vector2 b = ToFrame(x2, y2);
        return new NormRect(a.X, a.Y, b.X - a.X, b.Y - a.Y);
    }
}

internal static class FrameSampler
{
    /// <summary>
    /// Writes an I420 frame, or just <paramref name="region"/> of it, into a square float tensor of
    /// side <paramref name="size"/>, scaled to fit with black bars, as RGB or BGR values in
    /// 0..<paramref name="range"/>. Parts of the region outside the frame stay black.
    /// </summary>
    public static Letterbox Fill(
        ReadOnlySpan<byte> i420,
        FrameDimensions dims,
        Span<float> tensor,
        int size,
        bool channelsLast,
        bool bgr,
        float range,
        NormRect? region = null
    )
    {
        NormRect area = region ?? new NormRect(0, 0, 1, 1);
        float originX = area.X * dims.Width;
        float originY = area.Y * dims.Height;
        float areaW = area.W * dims.Width;
        float areaH = area.H * dims.Height;
        float scale = size / Math.Max(areaW, areaH);
        float padX = (size - areaW * scale) / 2;
        float padY = (size - areaH * scale) / 2;
        tensor[..(size * size * 3)].Clear();

        ReadOnlySpan<byte> yPlane = i420[..dims.YPlaneLength];
        ReadOnlySpan<byte> uPlane = i420.Slice(dims.YPlaneLength, dims.ChromaPlaneLength);
        ReadOnlySpan<byte> vPlane = i420.Slice(
            dims.YPlaneLength + dims.ChromaPlaneLength,
            dims.ChromaPlaneLength
        );

        int plane = size * size;
        float norm = range / 255f;
        int r = bgr ? 2 : 0;
        int b = bgr ? 0 : 2;
        for (int ty = 0; ty < size; ty++)
        {
            int sy = (int)MathF.Floor((ty + 0.5f - padY) / scale + originY);
            if (sy < 0 || sy >= dims.Height)
                continue;
            int sy2 = Math.Min(sy + 1, dims.Height - 1);
            for (int tx = 0; tx < size; tx++)
            {
                int sx = (int)MathF.Floor((tx + 0.5f - padX) / scale + originX);
                if (sx < 0 || sx >= dims.Width)
                    continue;
                int sx2 = Math.Min(sx + 1, dims.Width - 1);

                // A 2x2 average keeps fine detail from aliasing when shrinking a 1080p frame.
                float y =
                    (
                        yPlane[sy * dims.Width + sx]
                        + yPlane[sy * dims.Width + sx2]
                        + yPlane[sy2 * dims.Width + sx]
                        + yPlane[sy2 * dims.Width + sx2]
                    ) * 0.25f;
                int ci = (sy >> 1) * dims.ChromaWidth + (sx >> 1);
                float u = uPlane[ci] - 128f;
                float v = vPlane[ci] - 128f;

                float red = Math.Clamp(y + 1.402f * v, 0, 255) * norm;
                float green = Math.Clamp(y - 0.344f * u - 0.714f * v, 0, 255) * norm;
                float blue = Math.Clamp(y + 1.772f * u, 0, 255) * norm;

                int p = ty * size + tx;
                if (channelsLast)
                {
                    tensor[p * 3 + r] = red;
                    tensor[p * 3 + 1] = green;
                    tensor[p * 3 + b] = blue;
                }
                else
                {
                    tensor[r * plane + p] = red;
                    tensor[plane + p] = green;
                    tensor[b * plane + p] = blue;
                }
            }
        }

        return new Letterbox(scale, padX, padY, dims, originX, originY);
    }
}
