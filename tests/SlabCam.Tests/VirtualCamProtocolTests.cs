using System.Runtime.InteropServices;
using SlabCam.Sinks;
using SlabCam.Streaming;
using Xunit;

namespace SlabCam.Tests;

public sealed class VirtualCamProtocolTests
{
    [Fact]
    public void ProtocolConstantsAndHeaderLayoutAreStable()
    {
        Assert.Equal(56, Marshal.SizeOf<VirtualCamSharedHeader>());
        Assert.True(Marshal.SizeOf<VirtualCamSharedHeader>() <= VirtualCamProtocol.HeaderSizeBytes);
        Assert.Equal(VirtualCamProtocol.HeaderSizeBytes, VirtualCamProtocol.GetSlotOffset(0));
        Assert.Equal(
            VirtualCamProtocol.HeaderSizeBytes + VirtualCamProtocol.SlotStrideBytes,
            VirtualCamProtocol.GetSlotOffset(1)
        );
        Assert.True(
            VirtualCamProtocol.Nv12ByteSize(
                VirtualCamProtocol.MaxFrameWidth,
                VirtualCamProtocol.MaxFrameHeight
            ) <= VirtualCamProtocol.SlotStrideBytes
        );

        // Portrait 4K (1512x2688, 2160x3840) and Max sensor frames (3000x4000) must fit within limits & slot stride.
        foreach (var (w, h) in new[] { (1512, 2688), (2160, 3840), (3000, 4000) })
        {
            Assert.True(
                w <= VirtualCamProtocol.MaxFrameWidth && h <= VirtualCamProtocol.MaxFrameHeight
            );
            Assert.InRange(
                VirtualCamProtocol.Nv12ByteSize(w, h),
                1,
                VirtualCamProtocol.SlotStrideBytes
            );

            var fit = VirtualCamFrameBlitter.ComputeEvenFitRect(w, h, 1920, 1080);
            Assert.Equal(0, fit.DrawW % 2);
            Assert.Equal(0, fit.DrawH % 2);
            Assert.Equal(0, fit.OffsetX % 2);
            Assert.Equal(0, fit.OffsetY % 2);
            Assert.True(fit.DrawW > 0 && fit.DrawH > 0);
        }

        // Verified IMFVirtualCamera vtable indices (: IMFAttributes (30 methods) : IUnknown (3 methods)).
#pragma warning disable CA1416
        Assert.Equal(2, WindowsMfVirtualCamSink.VtblRelease);
        Assert.Equal(36, WindowsMfVirtualCamSink.VtblStart);
        Assert.Equal(37, WindowsMfVirtualCamSink.VtblStop);
        Assert.Equal(38, WindowsMfVirtualCamSink.VtblRemove);
#pragma warning restore CA1416
        Assert.EndsWith("logs", VirtualCamProtocol.LogsDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiagLogWritesFormattedLinesToOverrideDirectory()
    {
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "slabcam-diag-test-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            DiagLog.Initialize("test", tempDir);
            DiagLog.Info("UnitTest", "hello-mf-diagnostics");
            Assert.True(File.Exists(DiagLog.LogFilePath));

            using var fs = new FileStream(
                DiagLog.LogFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using var sr = new StreamReader(fs);
            string content = sr.ReadToEnd();
            Assert.Contains("[UnitTest] hello-mf-diagnostics", content, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public unsafe void ConvertYuv420pToNv12InterleavesChromaCorrectly()
    {
        const int w = 4;
        const int h = 4;
        byte[] yuv420 = new byte[w * h * 3 / 2];
        for (int i = 0; i < w * h; i++)
            yuv420[i] = (byte)(10 + i);
        // U plane (4 bytes)
        yuv420[16] = 100;
        yuv420[17] = 101;
        yuv420[18] = 102;
        yuv420[19] = 103;
        // V plane (4 bytes)
        yuv420[20] = 200;
        yuv420[21] = 201;
        yuv420[22] = 202;
        yuv420[23] = 203;

        byte[] nv12 = new byte[w * h * 3 / 2];
        fixed (byte* dst = nv12)
        {
            Assert.True(VirtualCamProtocol.ConvertYuv420pToNv12(yuv420, dst, w, h));
        }

        for (int i = 0; i < w * h; i++)
            Assert.Equal((byte)(10 + i), nv12[i]);

        Assert.Equal(new byte[] { 100, 200, 101, 201, 102, 202, 103, 203 }, nv12[16..]);
    }

    [Fact]
    public void ComputeEvenFitRectPreservesAspectAndEvenAlignment()
    {
        // Portrait 720x1280 inside 1280x720 -> pillarboxed, height=720, width=404 (even), centered.
        var portrait = VirtualCamFrameBlitter.ComputeEvenFitRect(720, 1280, 1280, 720);
        Assert.Equal(720, portrait.DrawH);
        Assert.Equal(0, portrait.DrawW % 2);
        Assert.Equal(0, portrait.OffsetX % 2);
        Assert.Equal(0, portrait.OffsetY);
        Assert.InRange(portrait.DrawW, 404, 406);

        // Square 1080x1080 inside 1280x720 -> 720x720 centered at x=280.
        var square = VirtualCamFrameBlitter.ComputeEvenFitRect(1080, 1080, 1280, 720);
        Assert.Equal((280, 0, 720, 720), square);
    }

    [Fact]
    public unsafe void BlitterHandlesStandbyExactNv12ScaledNv12AndRgb32()
    {
        const int dstW = 8;
        const int dstH = 4;
        const int pitch = 16; // Padded stride > dstW
        byte[] dstNv12 = new byte[pitch * dstH * 3 / 2];

        fixed (byte* dst = dstNv12)
        {
            VirtualCamFrameBlitter.WriteStandbyNv12(dst, pitch, dstW, dstH);
            Assert.Equal(VirtualCamFrameBlitter.StandbyY, dst[0]);
            Assert.Equal(VirtualCamFrameBlitter.NeutralUv, dst[dstH * pitch]);

            // Exact-match blit with padded pitch.
            byte[] srcExact = new byte[dstW * dstH * 3 / 2];
            Array.Fill(srcExact, (byte)200, 0, dstW * dstH);
            Array.Fill(srcExact, (byte)140, dstW * dstH, dstW * dstH / 2);

            fixed (byte* src = srcExact)
                VirtualCamFrameBlitter.BlitNv12ToNv12(src, dstW, dstH, dst, pitch, dstW, dstH);

            Assert.Equal(200, dst[0]);
            Assert.Equal(200, dst[pitch + dstW - 1]);
            Assert.Equal(140, dst[dstH * pitch + 2]);

            // Scaled pillarbox blit (4x4 square inside 8x4 landscape -> offX=2, drawW=4).
            byte[] srcSq = new byte[4 * 4 * 3 / 2];
            Array.Fill(srcSq, (byte)220, 0, 16);
            Array.Fill(srcSq, (byte)160, 16, 8);

            fixed (byte* src = srcSq)
                VirtualCamFrameBlitter.BlitNv12ToNv12(src, 4, 4, dst, pitch, dstW, dstH);

            Assert.Equal(VirtualCamFrameBlitter.StandbyY, dst[0]); // left pillarbox
            Assert.Equal(220, dst[2]); // active square
            Assert.Equal(VirtualCamFrameBlitter.StandbyY, dst[7]); // right pillarbox

            // NV12 -> RGB32 (both top-down positive pitch and bottom-up negative pitch).
            byte[] rgb = new byte[dstW * dstH * 4];
            fixed (byte* rgbPtr = rgb)
            fixed (byte* src = srcExact)
            {
                VirtualCamFrameBlitter.BlitNv12ToRgb32(
                    src,
                    dstW,
                    dstH,
                    rgbPtr,
                    dstW * 4,
                    dstW,
                    dstH
                );
                Assert.Equal(255, rgbPtr[3]); // alpha=255

                byte* bottomRow = rgbPtr + (dstH - 1) * dstW * 4;
                VirtualCamFrameBlitter.BlitNv12ToRgb32(
                    src,
                    dstW,
                    dstH,
                    bottomRow,
                    -(dstW * 4),
                    dstW,
                    dstH
                );
                Assert.Equal(255, rgbPtr[3]);
            }
        }
    }

    [Fact]
    public void SelectBetterServerErrorPreservesRootCauseOverStackTraceAndFrameWarnings()
    {
        string err = string.Empty;
        string[] lines =
        [
            "[server] ERROR: Video encoding error",
            "java.io.IOException: android.hardware.camera2.CameraAccessException: The system-wide limit for number of open cameras has been reached",
            "at com.genymobile.scrcpy.video.CameraCapture.init(CameraCapture.java:126)",
            "Caused by: android.hardware.camera2.CameraAccessException: The system-wide limit for number of open cameras has been reached, and more camera devices cannot be opened until previous instances are closed.",
            "at java.lang.Thread.run(Thread.java:1571)",
        ];

        foreach (string line in lines)
            err = StreamSession.SelectBetterServerError(err, line);

        Assert.StartsWith("android.hardware.camera2.CameraAccessException:", err);
        Assert.DoesNotContain("at java.lang.Thread.run", err);
        Assert.True(StreamSession.IsTransientCameraBusyError(err));

        string disconn = string.Empty;
        disconn = StreamSession.SelectBetterServerError(
            disconn,
            "[server] WARN: Camera disconnected"
        );
        disconn = StreamSession.SelectBetterServerError(
            disconn,
            "[server] WARN: Camera capture failed: frame 1050"
        );
        Assert.Equal("[server] WARN: Camera disconnected", disconn);
    }
}
