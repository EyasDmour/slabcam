using SlabCam.Models;

namespace SlabCam.Streaming;

/// <summary>
/// Builds the ffmpeg command line that turns the phone's compressed stream into raw I420 frames.
/// </summary>
/// <remarks>
/// Every codec is fed as IVF so ffmpeg sees explicit packet boundaries. A raw Annex-B H.264/H.265
/// pipe forces ffmpeg's parser to wait for the next start code before it can emit a frame, which
/// measured as two extra frames of latency for H.265 and one for H.264. The decoder is named
/// explicitly because the IVF demuxer only maps VP8/VP9/AV1 fourccs on its own, and because for AV1
/// ffmpeg otherwise picks libdav1d, which silently ignores <c>-hwaccel</c>.
/// </remarks>
internal static class FfmpegDecoder
{
    /// <summary>Resolves <see cref="DecoderBackend.Auto"/> to a concrete backend for this machine.</summary>
    public static DecoderBackend Resolve(
        DecoderBackend requested,
        string videoCodec,
        Func<string, bool>? pathExists = null
    )
    {
        if (requested != DecoderBackend.Auto)
            return requested;

        if (OperatingSystem.IsWindows())
            return DecoderBackend.D3D11va;
        if (!OperatingSystem.IsLinux())
            return DecoderBackend.Cpu;

        pathExists ??= Path.Exists;
        if (pathExists("/dev/nvidiactl"))
            return DecoderBackend.Cuda;

        // Most VA-API drivers in the wild cannot decode AV1, and ffmpeg's native AV1 decoder has
        // no software fallback, so only take VA-API automatically for H.264/H.265.
        bool isAv1 = VideoPresets.NormalizeVideoCodec(videoCodec) == "av1";
        if (!isAv1 && pathExists("/dev/dri/renderD128"))
            return DecoderBackend.Vaapi;

        return DecoderBackend.Cpu;
    }

    /// <summary>
    /// Hardware decoders (NVDEC, VA-API, D3D11VA) natively output NV12; asking ffmpeg for yuv420p
    /// inserts a multi-threaded CPU swscale filtergraph on every frame. Outputting NV12 lets ffmpeg
    /// skip swscale entirely while SlabCam de-interleaves UV in-process with SIMD.
    /// </summary>
    public static bool OutputsNv12(DecoderBackend backend) =>
        backend is DecoderBackend.Cuda or DecoderBackend.Vaapi or DecoderBackend.D3D11va;

    /// <summary>The ffmpeg arguments for a resolved (non-Auto) backend.</summary>
    public static List<string> BuildArguments(string videoCodec, DecoderBackend backend)
    {
        if (backend == DecoderBackend.Auto)
            throw new ArgumentException(
                "Resolve the backend before building arguments.",
                nameof(backend)
            );

        List<string> args =
        [
            "-hide_banner",
            "-loglevel",
            "error",
            "-flags",
            "low_delay",
            "-fpsprobesize",
            "0",
            "-analyzeduration",
            "100000",
        ];

        // Frame threading buffers one frame per thread; slice threading adds none.
        args.AddRange(
            backend == DecoderBackend.Cpu
                ? ["-thread_type", "slice"]
                : ["-hwaccel", backend.ToString().ToLowerInvariant()]
        );

        args.AddRange([
            "-f",
            "ivf",
            "-c:v",
            DecoderName(videoCodec, backend),
            "-i",
            "pipe:0",
            "-filter_threads",
            "1",
            "-fps_mode",
            "passthrough",
            "-enc_time_base",
            "demux",
            "-f",
            "rawvideo",
            "-pix_fmt",
            OutputsNv12(backend) ? "nv12" : "yuv420p",
            "-flush_packets",
            "1",
            "pipe:1",
        ]);
        return args;
    }

    internal static string DecoderName(string videoCodec, DecoderBackend backend) =>
        VideoPresets.NormalizeVideoCodec(videoCodec) switch
        {
            "h265" => "hevc",
            // ffmpeg's native AV1 decoder only works through a hwaccel.
            "av1" => backend == DecoderBackend.Cpu ? "libdav1d" : "av1",
            _ => "h264",
        };

    internal static string IvfFourCc(string videoCodec) =>
        VideoPresets.NormalizeVideoCodec(videoCodec) switch
        {
            "h265" => "HEVC",
            "av1" => "AV01",
            _ => "H264",
        };
}
