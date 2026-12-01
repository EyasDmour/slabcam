using SlabCam.Core.Models;
using SlabCam.Core.Processing;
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
                src[y * 4 + x] = y < 2 ? (x < 2 ? (byte)10 : (byte)20) : (x < 2 ? (byte)30 : (byte)40);
        }

        var processor = new FrameProcessor();
        byte[] dst = new byte[dims.Yuv420Length];

        processor.TransformYuv420(src, dims, dst, dims, new FrameTransform(CropRect.FullFrame, Mirror: true));
        Assert.Equal(20, dst[0]);
        Assert.Equal(10, dst[3]);

        processor.TransformYuv420(src, dims, dst, dims, new FrameTransform(CropRect.FullFrame, Flip180: true));
        Assert.Equal(40, dst[0]);
        Assert.Equal(10, dst[3 * 4 + 3]);

        processor.TransformYuv420(src, dims, dst, dims, new FrameTransform(new CropRect(0, 0, 0.5, 0.5), Mirror: true, Flip180: true));
        Assert.Equal(30, dst[0]);
        Assert.Equal(30, dst[3 * 4 + 3]);

        byte[] bgra = new byte[4 * 4 * 4];
        FrameDimensions previewDims = processor.Yuv420ToBgra32(src, dims, bgra, mirror: false, flip180: false, maxDim: 960);
        Assert.Equal(dims, previewDims);
        Assert.Equal(0xFF, bgra[3]); // Alpha byte is opaque.
    }
}
