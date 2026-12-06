using SlabCam.Models;
using SlabCam.Processing;
using Xunit;

namespace SlabCam.Tests;

public sealed class FrameProcessorTests
{
    [Fact]
    public void CropClampAndIdentityTransform()
    {
        CropRect clamped = CropRect.Clamped(-0.5, 0.95, 0.02, 0.5);
        Assert.True(clamped.W >= CropRect.MinSize);
        Assert.True(clamped.H >= 0.5);
        Assert.True(clamped.X >= 0.0);
        Assert.True(clamped.Y + clamped.H <= 1.0001);

        Assert.True(CropRect.FullFrame.IsFullFrame);

        var dims = new FrameDimensions(8, 4);
        byte[] src = new byte[dims.Yuv420Length];
        Array.Fill(src, (byte)128);
        for (int y = 0; y < dims.Height; y++)
        {
            for (int x = 0; x < dims.Width; x++)
                src[y * dims.Width + x] = (byte)(y * 10 + x);
        }

        byte[] dst = new byte[dims.Yuv420Length];
        var processor = new FrameProcessor();
        processor.TransformYuv420(src, dims, dst, dims, FrameTransform.Identity);
        Assert.Equal(src, dst);
    }

    [Fact]
    public void MirrorFlip180CropAndBgraPreview()
    {
        var dims = new FrameDimensions(4, 4);
        byte[] src = new byte[dims.Yuv420Length];
        Array.Fill(src, (byte)128);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
                src[y * 4 + x] =
                    y < 2 ? (x < 2 ? (byte)10 : (byte)20) : (x < 2 ? (byte)30 : (byte)40);
        }

        var processor = new FrameProcessor();
        byte[] dst = new byte[dims.Yuv420Length];

        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(CropRect.FullFrame, Mirror: true)
        );
        Assert.Equal(20, dst[0]);
        Assert.Equal(10, dst[3]);

        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(CropRect.FullFrame, Flip180: true)
        );
        Assert.Equal(40, dst[0]);
        Assert.Equal(10, dst[3 * 4 + 3]);

        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(new CropRect(0, 0, 0.5, 0.5), Mirror: true, Flip180: true)
        );
        Assert.Equal(30, dst[0]);
        Assert.Equal(30, dst[3 * 4 + 3]);

        byte[] bgra = new byte[4 * 4 * 4];
        FrameDimensions previewDims = processor.Yuv420ToBgra32(
            src,
            dims,
            bgra,
            mirror: false,
            flip180: false,
            maxDim: 960
        );
        Assert.Equal(dims, previewDims);
        Assert.Equal(0xFF, bgra[3]); // Alpha byte is opaque.
    }

    [Fact]
    public void MultiStripPreviewMatchesReferenceAcrossOrientations()
    {
        var dims = new FrameDimensions(320, 240);
        byte[] src = new byte[dims.Yuv420Length];
        int cw = dims.ChromaWidth;
        int ch = dims.ChromaHeight;

        for (int y = 0; y < dims.Height; y++)
        {
            for (int x = 0; x < dims.Width; x++)
                src[y * dims.Width + x] = (byte)((x * 7 + y * 13) & 0xFF);
        }

        for (int y = 0; y < ch; y++)
        {
            for (int x = 0; x < cw; x++)
            {
                src[dims.YPlaneLength + y * cw + x] = (byte)((32 + x * 5 + y * 3) & 0xFF);
                src[dims.YPlaneLength + dims.ChromaPlaneLength + y * cw + x] = (byte)(
                    (180 - x * 3 + y * 7) & 0xFF
                );
            }
        }

        var processor = new FrameProcessor();
        byte[] bgra = new byte[dims.Width * dims.Height * 4];

        (bool Mirror, bool Flip180)[] cases =
        [
            (false, false),
            (true, false),
            (false, true),
            (true, true),
        ];

        foreach ((bool mirror, bool flip180) in cases)
        {
            FrameDimensions outDims = processor.Yuv420ToBgra32(
                src,
                dims,
                bgra,
                mirror,
                flip180,
                maxDim: 960
            );
            Assert.Equal(dims, outDims);

            bool flipX = mirror ^ flip180;
            bool flipY = flip180;
            for (int dy = 0; dy < dims.Height; dy += 17)
            {
                int sy = flipY ? dims.Height - 1 - dy : dy;
                int cy = Math.Min(sy >> 1, ch - 1);
                for (int dx = 0; dx < dims.Width; dx += 19)
                {
                    int sx = flipX ? dims.Width - 1 - dx : dx;
                    int cx = Math.Min(sx >> 1, cw - 1);

                    int c = src[sy * dims.Width + sx] - 16;
                    int d = src[dims.YPlaneLength + cy * cw + cx] - 128;
                    int e = src[dims.YPlaneLength + dims.ChromaPlaneLength + cy * cw + cx] - 128;
                    int cScaled = 298 * c;
                    byte expectedR = (byte)Math.Clamp((cScaled + 409 * e + 128) >> 8, 0, 255);
                    byte expectedG = (byte)
                        Math.Clamp((cScaled - 100 * d - 208 * e + 128) >> 8, 0, 255);
                    byte expectedB = (byte)Math.Clamp((cScaled + 516 * d + 128) >> 8, 0, 255);

                    int idx = (dy * dims.Width + dx) * 4;
                    Assert.Equal(expectedB, bgra[idx + 0]);
                    Assert.Equal(expectedG, bgra[idx + 1]);
                    Assert.Equal(expectedR, bgra[idx + 2]);
                    Assert.Equal(0xFF, bgra[idx + 3]);
                }
            }
        }
    }

    [Fact]
    public void MultiStripTransformYuv420HandlesFastPathsAndCroppedMaps()
    {
        var dims = new FrameDimensions(320, 240);
        byte[] src = new byte[dims.Yuv420Length];
        for (int i = 0; i < src.Length; i++)
            src[i] = (byte)((i * 29 + 7) & 0xFF);

        var processor = new FrameProcessor();
        byte[] dst = new byte[dims.Yuv420Length];

        // Identity
        processor.TransformYuv420(src, dims, dst, dims, FrameTransform.Identity);
        Assert.Equal(src, dst);

        // Mirror only (FlipX = true, FlipY = false)
        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(CropRect.FullFrame, Mirror: true)
        );
        Assert.Equal(src[dims.Width - 1], dst[0]);
        Assert.Equal(src[0], dst[dims.Width - 1]);
        Assert.Equal(src[dims.YPlaneLength + dims.ChromaWidth - 1], dst[dims.YPlaneLength]);

        // Flip180 only (FlipX = true, FlipY = true)
        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(CropRect.FullFrame, Flip180: true)
        );
        Assert.Equal(src[dims.YPlaneLength - 1], dst[0]);
        Assert.Equal(src[0], dst[dims.YPlaneLength - 1]);

        // Mirror + Flip180 (FlipX = false, FlipY = true)
        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(CropRect.FullFrame, Mirror: true, Flip180: true)
        );
        Assert.Equal(src[(dims.Height - 1) * dims.Width], dst[0]);
        Assert.Equal(src[0], dst[(dims.Height - 1) * dims.Width]);

        // Crop + Mirror (mapped parallel path + cache invalidation)
        processor.TransformYuv420(
            src,
            dims,
            dst,
            dims,
            new FrameTransform(new CropRect(0.25, 0.25, 0.5, 0.5), Mirror: true)
        );
        int sampleSx = (int)Math.Floor((1.0 - (0.25 + 0.5 * (0.5 / dims.Width))) * dims.Width);
        int sampleSy = (int)Math.Floor((0.25 + 0.5 * (0.5 / dims.Height)) * dims.Height);
        Assert.Equal(src[sampleSy * dims.Width + sampleSx], dst[0]);
    }
}
