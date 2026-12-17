using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SlabCam.Models;
using SlabCam.Platform;

namespace SlabCam.Streaming;

/// <summary>
/// One ffmpeg decoder process: IVF-framed packets go in on stdin, raw I420 frames come out on
/// stdout. Tracks packets fed versus frames decoded so callers can see how far behind it is.
/// </summary>
internal sealed partial class DecoderPipe : IDisposable
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly IvfFramer _framer = new();
    private long _packetsFed;
    private long _framesDecoded;

    private DecoderPipe(Process process, DecoderBackend backend, FrameDimensions dimensions)
    {
        _process = process;
        _stdin = process.StandardInput.BaseStream;
        Backend = backend;
        Dimensions = dimensions;
    }

    public DecoderBackend Backend { get; }
    public FrameDimensions Dimensions { get; }
    public bool OutputsNv12 => FfmpegDecoder.OutputsNv12(Backend);
    public Process Process => _process;
    public bool HasExited => _process.HasExited;
    public long PacketsFed => Interlocked.Read(ref _packetsFed);
    public long FramesDecoded => Interlocked.Read(ref _framesDecoded);

    /// <summary>Packets written to ffmpeg whose frames have not come back out yet.</summary>
    public long FramesInFlight => Math.Max(0, PacketsFed - FramesDecoded);

    public static async Task<DecoderPipe> StartAsync(
        string ffmpegBin,
        string videoCodec,
        DecoderBackend backend,
        FrameDimensions dimensions,
        int fps,
        CancellationToken ct
    )
    {
        ProcessStartInfo psi = ToolPaths.CreateStartInfo(
            ffmpegBin,
            FfmpegDecoder.BuildArguments(videoCodec, backend)
        );
        psi.RedirectStandardInput = true;
        Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg video decoder.");

        if (OperatingSystem.IsLinux())
        {
            TryResizeLinuxPipe(process.StandardInput.BaseStream, 256 * 1024);
            TryResizeLinuxPipe(process.StandardOutput.BaseStream, 1024 * 1024);
        }

        var pipe = new DecoderPipe(process, backend, dimensions);
        byte[] header = IvfFramer.CreateFileHeader(
            FfmpegDecoder.IvfFourCc(videoCodec),
            dimensions.Width,
            dimensions.Height,
            fps
        );
        await pipe._stdin.WriteAsync(header, ct).ConfigureAwait(false);
        await pipe._stdin.FlushAsync(ct).ConfigureAwait(false);
        return pipe;
    }

    public void SetPendingConfig(ReadOnlySpan<byte> configPacket) =>
        _framer.SetPendingConfig(configPacket);

    /// <summary>The buffer the next media packet must be read into.</summary>
    public Memory<byte> BeginPacket(int size) => _framer.BeginFrame(size);

    /// <summary>Sends the packet read via <see cref="BeginPacket"/> to ffmpeg.</summary>
    public async ValueTask SendPacketAsync(CancellationToken ct)
    {
        ReadOnlyMemory<byte> frame = _framer.CompleteFrame();
        await _stdin.WriteAsync(frame, ct).ConfigureAwait(false);
        await _stdin.FlushAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _packetsFed);
    }

    public void OnFramesDecoded(int count) => Interlocked.Add(ref _framesDecoded, count);

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }

        _process.Dispose();
    }

    private const int LinuxFSetPipeSz = 1031;

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int LinuxFcntl(int fd, int cmd, int arg);

    [SupportedOSPlatform("linux")]
    private static void TryResizeLinuxPipe(Stream stream, int sizeBytes)
    {
        if (stream is not FileStream fs)
            return;

        bool refAdded = false;
        try
        {
            fs.SafeFileHandle.DangerousAddRef(ref refAdded);
            int fd = (int)fs.SafeFileHandle.DangerousGetHandle();
            if (fd >= 0)
                _ = LinuxFcntl(fd, LinuxFSetPipeSz, sizeBytes);
        }
        catch (ObjectDisposedException)
        {
            // Process already gone; the OS default pipe size applies.
        }
        finally
        {
            if (refAdded)
                fs.SafeFileHandle.DangerousRelease();
        }
    }
}
