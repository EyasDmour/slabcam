using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Platform;
using SlabCam.Processing;
using SlabCam.Sinks;

namespace SlabCam.Streaming;

public delegate void PreviewFrameHandler(ReadOnlySpan<byte> bgraPixels, FrameDimensions dimensions);

public sealed partial class StreamSession : IAsyncDisposable
{
    private readonly record struct ControlCommand(byte[] Payload);

    private readonly record struct AttemptResult(
        bool ShouldRetry,
        int RetryDelayMs,
        bool WasHealthySession,
        bool DropCodecOptions = false,
        bool FallBackToCpuDecoder = false
    );

    private const int MaxStartupRetries = 2;
    private const int MaxMidStreamReconnects = 3;
    private const double HealthySessionSeconds = 10.0;

    [GeneratedRegex(@"Set camera zoom:\s*([0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex ServerZoomRegex();

    private readonly EffectPipeline _pipeline;
    private readonly FrameProcessor _previewConverter = new();
    private readonly FrameProcessor _previewOverlayScaler = new();
    private readonly IVideoSink _videoSink;
    private readonly object _transformLock = new();
    private readonly Lock _lifecycleLock = new();

    private FrameTransform _transform = FrameTransform.Identity;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private Task? _stopTask;
    private Channel<ControlCommand>? _controlChannel;

    private string? _adbBin;
    private string? _activeSerial;
    private int _forwardPort;
    private bool _keepOutputOpen;
    private FrameDimensions _openSinkDims;
    private string _openSinkDevice = string.Empty;
    private double _currentZoom = 1.0;
    private volatile bool _currentTorch;
    private volatile bool _reapplyTorchAfterReset;
    private long _targetZoomStep;
    private int _pendingZoomEchoes;
    private bool _atZoomMin;
    private bool _atZoomMax;
    private double _zoomMin = 0.6;
    private double _zoomMax = 30.0;

    private byte[] _rawAccum = [];
    private byte[] _nv12ScratchV = [];
    private byte[] _previewOverlayYuv = [];
    private byte[] _previewBgra = [];

    public StreamSession(EffectPipeline pipeline, IVideoSink? sink = null)
    {
        _pipeline = pipeline;
        _videoSink = sink ?? VideoSinkFactory.CreatePlatformSink();
    }

    // Instrumentation seams: with no implementation the compiler removes these calls, including
    // their argument expressions. Local-only *.local.cs files (gitignored) may implement them.
    partial void TraceSessionOpened(
        StreamConfig config,
        DecoderBackend backend,
        FrameDimensions dims
    );

    partial void TracePacket(
        long arrivalTick,
        ScrcpyPacketHeader header,
        LatencyGuard guard,
        long framesInFlight,
        PacketVerdict verdict
    );

    partial void TraceDecoderWrite(long startTick, long endTick);

    partial void TraceFrame(
        long decodedTick,
        long processedTick,
        long deliveredTick,
        int framesInBurst,
        bool delivered
    );

    public event Action<FrameDimensions>? StreamStarted;
    public event Action? StreamStopped;
    public event Action<string>? StreamError;
    public event Action<double>? LiveFpsChanged;
    public event Action<double>? LiveBandwidthMbpsChanged;

    /// <summary>
    /// Average time from a packet arriving from the phone to its frame reaching the virtual camera,
    /// in milliseconds, once a second. The phone's own capture and encode time is not included.
    /// </summary>
    public event Action<double>? LiveLatencyMsChanged;

    // Arrival times of packets sent to the decoder, matched to frames in decode order.
    private readonly ConcurrentQueue<long> _packetArrivals = new();
    public event Action<double>? ZoomSynced;
    public event PreviewFrameHandler? PreviewFrameReady;

    private volatile bool _previewEnabled = true;

    /// <summary>Off, no preview frames are copied or converted; the camera feed is unaffected.</summary>
    public bool PreviewEnabled
    {
        get => _previewEnabled;
        set => _previewEnabled = value;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _runTask is { IsCompleted: false };
        }
    }

    public void UpdateLiveTransform(FrameTransform transform)
    {
        lock (_transformLock)
        {
            _transform = transform;
        }
    }

    public void Start(StreamConfig config)
    {
        var cts = new CancellationTokenSource();
        var controlChannel = Channel.CreateUnbounded<ControlCommand>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false }
        );

        lock (_lifecycleLock)
        {
            if (_stopTask is not null || _runTask is { IsCompleted: false })
            {
                cts.Dispose();
                throw new InvalidOperationException("StreamSession is already running.");
            }

            _cts = cts;
            _controlChannel = controlChannel;

            _zoomMin = Math.Max(0.1, config.ZoomMin);
            _zoomMax = Math.Max(_zoomMin, config.ZoomMax);
            double clamped = Math.Clamp(config.InitialZoom, _zoomMin, _zoomMax);
            _currentZoom = clamped;
            _currentTorch = config.InitialTorch;
            _targetZoomStep = ZoomToStep(clamped);
            Interlocked.Exchange(ref _pendingZoomEchoes, 0);
            _atZoomMin = clamped <= _zoomMin + 0.005;
            _atZoomMax = clamped >= _zoomMax - 0.005;

            _runTask = Task.Run(() => RunAsync(config, cts.Token));
        }
    }

    /// <param name="keepOutputOpen">
    /// Keep the virtual camera open for an immediate restart, so apps reading it keep their feed.
    /// </param>
    public Task StopAsync(bool keepOutputOpen = false)
    {
        CancellationTokenSource? cts;
        Task? runTask;
        Channel<ControlCommand>? controlChannel;
        lock (_lifecycleLock)
        {
            if (_stopTask is not null)
            {
                if (!keepOutputOpen)
                    _keepOutputOpen = false;
                return _stopTask;
            }
            if (_cts is null)
                return Task.CompletedTask;

            _keepOutputOpen = keepOutputOpen;
            cts = _cts;
            runTask = _runTask;
            controlChannel = _controlChannel;
            Task stopTask = StopCoreAsync(cts, runTask, controlChannel);
            if (!stopTask.IsCompleted)
                _stopTask = stopTask;
            return stopTask;
        }
    }

    private async Task StopCoreAsync(
        CancellationTokenSource cts,
        Task? runTask,
        Channel<ControlCommand>? controlChannel
    )
    {
        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
            controlChannel?.Writer.TryComplete();

            if (runTask is not null)
            {
                try
                {
                    await runTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on clean shutdown.
                }
                catch
                {
                    // RunAsync surfaces unexpected errors via StreamError.
                }
            }
        }
        finally
        {
            cts.Dispose();
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_cts, cts))
                    _cts = null;
                if (ReferenceEquals(_runTask, runTask))
                    _runTask = null;
                if (ReferenceEquals(_controlChannel, controlChannel))
                    _controlChannel = null;
                _keepOutputOpen = false;
                _stopTask = null;
            }
        }
    }

    public void SetTargetZoom(double targetZoom)
    {
        if (_controlChannel is null || _cts is null || _cts.IsCancellationRequested)
            return;

        double target = Math.Clamp(targetZoom, _zoomMin, _zoomMax);
        long dstStep = ZoomToStep(target);
        long delta = dstStep - _targetZoomStep;

        bool wantMin = target <= _zoomMin + 0.005;
        bool wantMax = target >= _zoomMax - 0.005;
        if (wantMin && !_atZoomMin)
            delta -= 2;
        else if (wantMax && !_atZoomMax)
            delta += 2;

        _atZoomMin = wantMin;
        _atZoomMax = wantMax;

        if (delta == 0)
            return;

        byte msgType = delta > 0 ? ScrcpyControl.CameraZoomIn : ScrcpyControl.CameraZoomOut;
        int count = (int)Math.Min(Math.Abs(delta), 128);
        byte[] payload = new byte[count];
        Array.Fill(payload, msgType);

        _targetZoomStep = dstStep;
        _currentZoom = target;
        Interlocked.Add(ref _pendingZoomEchoes, count);
        _controlChannel.Writer.TryWrite(new ControlCommand(payload));
    }

    public void SetTorch(bool enabled)
    {
        _currentTorch = enabled;
        if (!enabled)
            _reapplyTorchAfterReset = false;
        if (_controlChannel is null || _cts is null || _cts.IsCancellationRequested)
            return;

        byte[] payload = [ScrcpyControl.CameraSetTorch, enabled ? (byte)1 : (byte)0];
        _controlChannel.Writer.TryWrite(new ControlCommand(payload));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        CloseSink();
        _videoSink.Dispose();
    }

    /// <summary>
    /// Supervises scrcpy-server attempts with three distinct recovery paths:
    /// (1) transient Camera2 busy errors on startup, (2) one-shot retry without MediaCodec
    /// encoder hints if rejected at startup, and (3) seamless mid-stream auto-reconnect on
    /// temporary phone camera evictions (keeping the virtual camera sink open across retries).
    /// </summary>
    private async Task RunAsync(StreamConfig config, CancellationToken ct)
    {
        try
        {
            int startupRetries = 0;
            int reconnects = 0;

            for (int attempt = 0; !ct.IsCancellationRequested; attempt++)
            {
                StreamConfig attemptConfig =
                    attempt == 0
                        ? config
                        : config with
                        {
                            InitialZoom = _currentZoom,
                            InitialTorch = _currentTorch,
                        };

                if (attempt > 0)
                {
                    _targetZoomStep = ZoomToStep(_currentZoom);
                    Interlocked.Exchange(ref _pendingZoomEchoes, 0);
                }

                AttemptResult result = await RunAttemptAsync(
                        attemptConfig,
                        attempt,
                        startupRetries < MaxStartupRetries,
                        reconnects < MaxMidStreamReconnects,
                        hasPriorReconnect: reconnects > 0,
                        ct
                    )
                    .ConfigureAwait(false);

                if (result.WasHealthySession)
                    reconnects = 0;

                if (!result.ShouldRetry)
                    break;

                if (result.FallBackToCpuDecoder)
                {
                    config = config with { Decoder = DecoderBackend.Cpu };
                    await Task.Delay(result.RetryDelayMs, ct).ConfigureAwait(false);
                    continue;
                }

                if (result.DropCodecOptions)
                {
                    config = config with { VideoCodecOptions = null };
                    await Task.Delay(result.RetryDelayMs, ct).ConfigureAwait(false);
                    continue;
                }

                if (result.RetryDelayMs >= 1300)
                    reconnects++;
                else if (reconnects > 0)
                    reconnects++;
                else
                    startupRetries++;

                await Task.Delay(result.RetryDelayMs, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!_keepOutputOpen)
                CloseSink();
            StreamStopped?.Invoke();
        }
    }

    private void EnsureSinkOpen(StreamConfig config, FrameDimensions dims)
    {
        if (_videoSink.IsOpen && _openSinkDims == dims && _openSinkDevice == config.VirtualDevice)
            return;

        double fps = config.TargetFps > 0 ? config.TargetFps : 30.0;
        if (
            _videoSink.Open(config.VirtualDevice, dims.Width, dims.Height, fps) is SinkOpenError err
        )
            throw new InvalidOperationException(err.Message);

        _openSinkDims = dims;
        _openSinkDevice = config.VirtualDevice;
    }

    /// <summary>Closes the virtual camera device if a stopped session left it open.</summary>
    public void ReleaseOutput()
    {
        if (!IsRunning)
            CloseSink();
    }

    private void CloseSink()
    {
        _videoSink.Close();
        _openSinkDims = default;
        _openSinkDevice = string.Empty;
    }

    /// <summary>Asks scrcpy to restart its encoder, which starts with a fresh keyframe.</summary>
    private void RequestKeyFrame()
    {
        if (_currentTorch)
            _reapplyTorchAfterReset = true;
        _controlChannel?.Writer.TryWrite(new ControlCommand([ScrcpyControl.ResetVideo]));
    }

    private static async Task ObserveQuietlyAsync(Task? task)
    {
        if (task is null)
            return;
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
            when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The decoder was torn down on purpose.
        }
    }

    private async Task<AttemptResult> RunAttemptAsync(
        StreamConfig config,
        int attempt,
        bool allowStartupRetry,
        bool allowReconnect,
        bool hasPriorReconnect,
        CancellationToken ct
    )
    {
        Process? serverProc = null;
        DecoderPipe? decoder = null;
        Task? decodeTask = null;
        TcpClient? videoClient = null;
        TcpClient? controlClient = null;
        Task? controlWriterTask = null;
        Task? serverOutTask = null;
        Task? serverErrTask = null;
        Task? ffmpegErrTask = null;
        object errorLock = new();
        string serverErrorTail = string.Empty;
        bool forwardActive = false;
        bool sessionOpened = false;
        long openedAtTick = 0;
        _reapplyTorchAfterReset = false;
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken attemptCt = attemptCts.Token;

        string GetErrorTail()
        {
            lock (errorLock)
                return serverErrorTail;
        }

        void UpdateErrorTail(string candidate)
        {
            lock (errorLock)
                serverErrorTail = SelectBetterServerError(serverErrorTail, candidate);
        }

        async Task<AttemptResult> HandleAttemptFailureAsync(Exception ex)
        {
            if (serverErrTask is not null)
                await Task.WhenAny(serverErrTask, Task.Delay(150, ct)).ConfigureAwait(false);

            string errTail = GetErrorTail();
            bool wasHealthy =
                sessionOpened
                && openedAtTick != 0
                && Stopwatch.GetElapsedTime(openedAtTick).TotalSeconds >= HealthySessionSeconds;

            if (
                sessionOpened
                && IsRecoverableCameraDisconnectError(errTail)
                && (allowReconnect || wasHealthy)
            )
            {
                return new AttemptResult(true, 1400, wasHealthy);
            }

            if (!sessionOpened && IsTransientCameraBusyError(errTail))
            {
                if (hasPriorReconnect && allowReconnect)
                {
                    return new AttemptResult(true, 1200, false);
                }

                if (allowStartupRetry)
                {
                    int delayMs = attempt == 0 ? 700 : 1500;

                    return new AttemptResult(true, delayMs, false);
                }
            }

            // A hardware decoder that died or never produced a frame gets one retry on the CPU.
            if (
                decoder is { Backend: not DecoderBackend.Cpu, FramesDecoded: 0 } failed
                && (failed.HasExited || ex is DecoderStalledException)
            )
                return new AttemptResult(true, 300, false, FallBackToCpuDecoder: true);

            if (
                !sessionOpened
                && !string.IsNullOrEmpty(config.VideoCodecOptions)
                && IsEncoderConfigurationError(errTail)
                && !IsTransientCameraBusyError(errTail)
            )
            {
                return new AttemptResult(true, 500, false, DropCodecOptions: true);
            }

            string logLabel =
                ex is EndOfStreamException ? "EndOfStreamException" : "RunAttempt exception";
            string uiMessage = !string.IsNullOrEmpty(errTail)
                ? errTail
                : (ex is EndOfStreamException ? "Phone camera stream disconnected." : ex.Message);
            StreamError?.Invoke(uiMessage);
            return new AttemptResult(false, 0, wasHealthy);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(config.Serial))
                throw new InvalidOperationException("No Android device selected.");

            string serverJar = string.IsNullOrEmpty(config.ServerJarPath)
                ? ToolPaths.FindScrcpyServerJar()
                : config.ServerJarPath;
            if (string.IsNullOrEmpty(serverJar) || !File.Exists(serverJar))
                throw new FileNotFoundException("Missing scrcpy-server.");

            string adbBin = ToolPaths.FindBundledTool("adb");
            if (string.IsNullOrEmpty(adbBin))
                throw new FileNotFoundException("Missing adb binary.");

            string ffmpegBin = ToolPaths.FindBundledTool("ffmpeg");
            if (string.IsNullOrEmpty(ffmpegBin))
                throw new FileNotFoundException("Missing ffmpeg binary.");

            _adbBin = adbBin;
            _activeSerial = config.Serial;

            long pushT0 = Stopwatch.GetTimestamp();
            var jarInfo = new FileInfo(serverJar);
            await RunSimpleProcessAsync(
                    adbBin,
                    ["-s", config.Serial, "push", serverJar, "/data/local/tmp/scrcpy-server.jar"],
                    "adb push failed.",
                    ct
                )
                .ConfigureAwait(false);

            int port = PickFreeLoopbackPort();
            string scid = $"{Random.Shared.Next() & 0x7FFFFFFF:x8}";

            await RunSimpleProcessAsync(
                    adbBin,
                    ["-s", config.Serial, "forward", $"tcp:{port}", $"localabstract:scrcpy_{scid}"],
                    "adb forward failed.",
                    ct
                )
                .ConfigureAwait(false);
            _forwardPort = port;
            forwardActive = true;

            List<string> serverArgs = BuildServerArgs(config, scid);

            ProcessStartInfo serverPsi = ToolPaths.CreateStartInfo(adbBin, serverArgs);

            serverProc = Process.Start(serverPsi)
                ?? throw new InvalidOperationException("Failed to start adb shell scrcpy-server.");

            Action<double> onZoomLine = z =>
            {
                if (DecrementIfPositive(ref _pendingZoomEchoes))
                    return;

                _currentZoom = z;
                _targetZoomStep = ZoomToStep(z);
                _atZoomMin = z <= _zoomMin + 0.005;
                _atZoomMax = z >= _zoomMax - 0.005;
                ZoomSynced?.Invoke(z);
            };

            serverOutTask = DrainServerStreamAsync(
                serverProc.StandardOutput,
                treatAllLinesAsError: false,
                onZoomLine,
                UpdateErrorTail,
                attemptCt
            );
            serverErrTask = DrainServerStreamAsync(
                serverProc.StandardError,
                treatAllLinesAsError: true,
                onZoomLine,
                UpdateErrorTail,
                attemptCt
            );

            long connectT0 = Stopwatch.GetTimestamp();
            videoClient = await ConnectVideoAndReadDummyAsync(
                    port,
                    GetErrorTail,
                    () => serverProc.HasExited,
                    serverErrTask,
                    ct
                )
                .ConfigureAwait(false);
            NetworkStream videoStream = videoClient.GetStream();

            controlClient = new TcpClient { NoDelay = true };
            await controlClient.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            NetworkStream controlStream = controlClient.GetStream();
            controlWriterTask = DrainControlChannelAsync(
                controlStream,
                _controlChannel!,
                attemptCt
            );

            string videoCodec = VideoPresets.NormalizeVideoCodec(config.VideoCodec);
            DecoderBackend backend = FfmpegDecoder.Resolve(config.Decoder, videoCodec);
            int streamFps = config.TargetFps > 0 ? config.TargetFps : 30;

            byte[] headerBuf = new byte[ScrcpyPacketHeader.Size];
            await ReadExactAsync(videoStream, headerBuf.AsMemory(0, 4), ct).ConfigureAwait(false);
            uint receivedCodecId = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(0, 4));

            if (receivedCodecId != VideoPresets.ScrcpyCodecId(videoCodec))
                throw new InvalidOperationException(
                    $"Unexpected scrcpy video codec header (0x{receivedCodecId:x8})."
                );

            FrameDimensions streamDims = default;
            byte[] configBuf = [];
            var latencyGuard = new LatencyGuard(1000.0 / streamFps);
            long sessionOriginTick = Stopwatch.GetTimestamp();
            long bwWindowStart = sessionOriginTick;
            long bwBytes = 0;
            // ~3 s of packets without a single decoded frame means the hardware decoder is broken.
            long stallPacketLimit = streamFps * 3L;

            while (!ct.IsCancellationRequested)
            {
                await ReadExactAsync(videoStream, headerBuf, ct).ConfigureAwait(false);
                var header = ScrcpyPacketHeader.Parse(headerBuf);

                if (header.IsSession)
                {
                    FrameDimensions dims = header.SessionDimensions;
                    if (!dims.IsValid || dims.Width > 8192 || dims.Height > 8192)
                        throw new InvalidOperationException(
                            $"Invalid camera session resolution: {dims.Width}x{dims.Height}"
                        );

                    EnsureSinkOpen(config, dims);

                    if (decoder is null || decoder.Dimensions != dims)
                    {
                        // A size change mid-attempt needs a decoder (and frame reader) sized for it.
                        if (decoder is not null)
                        {
                            decoder.Dispose();
                            await ObserveQuietlyAsync(decodeTask).ConfigureAwait(false);
                        }

                        decoder = await DecoderPipe
                            .StartAsync(ffmpegBin, videoCodec, backend, dims, streamFps, ct)
                            .ConfigureAwait(false);
                        DecoderPipe started = decoder;
                        ffmpegErrTask = DrainFfmpegErrorsAsync(
                            started.Process,
                            UpdateErrorTail,
                            attemptCt
                        );
                        _packetArrivals.Clear();
                        decodeTask = Task.Run(
                            () => ReadDecodedFramesAsync(started, attemptCt),
                            attemptCt
                        );
                    }

                    if (!sessionOpened || streamDims != dims)
                    {
                        sessionOpened = true;
                        openedAtTick = Stopwatch.GetTimestamp();
                        streamDims = dims;
                        TraceSessionOpened(config, backend, dims);
                        StreamStarted?.Invoke(streamDims);
                    }

                    continue;
                }

                int pktSize = header.PacketSize;
                if (pktSize < 0 || pktSize > 32 * 1024 * 1024)
                    throw new InvalidOperationException(
                        $"Corrupt video packet size ({pktSize} bytes)."
                    );
                if (pktSize == 0)
                    continue;
                if (decoder is null)
                    throw new InvalidOperationException(
                        "Video packet received before the session header."
                    );

                if (header.IsConfig)
                {
                    if (configBuf.Length < pktSize)
                        configBuf = new byte[pktSize];
                    await ReadExactAsync(videoStream, configBuf.AsMemory(0, pktSize), ct)
                        .ConfigureAwait(false);
                    decoder.SetPendingConfig(configBuf.AsSpan(0, pktSize));
                    continue;
                }

                await ReadExactAsync(videoStream, decoder.BeginPacket(pktSize), ct)
                    .ConfigureAwait(false);
                long arrivalTick = Stopwatch.GetTimestamp();

                bwBytes += pktSize;
                TimeSpan bwElapsed = Stopwatch.GetElapsedTime(bwWindowStart, arrivalTick);
                if (bwElapsed.TotalSeconds >= 1.0)
                {
                    LiveBandwidthMbpsChanged?.Invoke(
                        bwBytes * 8.0 / (bwElapsed.TotalSeconds * 1_000_000.0)
                    );
                    bwBytes = 0;
                    bwWindowStart = arrivalTick;
                }

                if (decoder.HasExited)
                    throw new InvalidOperationException(
                        $"ffmpeg decoder exited unexpectedly (code {decoder.Process.ExitCode})."
                    );
                if (decoder.FramesDecoded == 0 && decoder.PacketsFed >= stallPacketLimit)
                    throw new DecoderStalledException(
                        $"The {backend} decoder produced no frames; it may not support {videoCodec} here."
                    );

                PacketVerdict verdict = latencyGuard.Evaluate(
                    Stopwatch.GetElapsedTime(sessionOriginTick, arrivalTick).TotalMilliseconds,
                    header.PtsUs,
                    header.IsKeyFrame,
                    decoder.FramesInFlight
                );
                TracePacket(arrivalTick, header, latencyGuard, decoder.FramesInFlight, verdict);

                switch (verdict)
                {
                    case PacketVerdict.Forward:
                        if (_reapplyTorchAfterReset && header.IsKeyFrame)
                        {
                            _reapplyTorchAfterReset = false;
                            if (_currentTorch)
                                _controlChannel?.Writer.TryWrite(
                                    new ControlCommand([ScrcpyControl.CameraSetTorch, 1])
                                );
                        }
                        if (_packetArrivals.Count < 256)
                            _packetArrivals.Enqueue(arrivalTick);
                        long writeStart = Stopwatch.GetTimestamp();
                        await decoder.SendPacketAsync(ct).ConfigureAwait(false);
                        TraceDecoderWrite(writeStart, Stopwatch.GetTimestamp());
                        break;
                    case PacketVerdict.DropAndRequestKeyFrame:
                        RequestKeyFrame();
                        break;
                }
            }

            await ObserveQuietlyAsync(decodeTask).ConfigureAwait(false);

            bool wasHealthy =
                sessionOpened
                && openedAtTick != 0
                && Stopwatch.GetElapsedTime(openedAtTick).TotalSeconds >= HealthySessionSeconds;
            return new AttemptResult(false, 0, wasHealthy);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AttemptResult(false, 0, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return await HandleAttemptFailureAsync(ex).ConfigureAwait(false);
        }
        finally
        {
            await attemptCts.CancelAsync().ConfigureAwait(false);
            _pipeline.ResetAll();
            controlClient?.Dispose();
            videoClient?.Dispose();
            decoder?.Dispose();
            StopServerProcess(serverProc, config.TargetFps > 60 ? 3500 : 1500);

            if (
                forwardActive
                && _forwardPort > 0
                && !string.IsNullOrEmpty(_adbBin)
                && !string.IsNullOrEmpty(_activeSerial)
            )
            {
                try
                {
                    ProcessStartInfo rmPsi = ToolPaths.CreateStartInfo(
                        _adbBin,
                        ["-s", _activeSerial, "forward", "--remove", $"tcp:{_forwardPort}"]
                    );
                    using Process? rm = Process.Start(rmPsi);
                    rm?.WaitForExit(1000);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            if (controlWriterTask is not null)
                await controlWriterTask.ConfigureAwait(false);
            if (serverOutTask is not null)
            {
                try
                {
                    await serverOutTask.ConfigureAwait(false);
                }
                catch { }
            }
            if (serverErrTask is not null)
            {
                try
                {
                    await serverErrTask.ConfigureAwait(false);
                }
                catch { }
            }
            if (ffmpegErrTask is not null)
            {
                try
                {
                    await ffmpegErrTask.ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task ReadDecodedFramesAsync(DecoderPipe decoder, CancellationToken ct)
    {
        FrameDimensions dims = decoder.Dimensions;
        int frameBytes = dims.Yuv420Length;
        if (_rawAccum.Length < frameBytes * 2)
            _rawAccum = new byte[frameBytes * 2];

        int buffered = 0;
        long sessionStartTick = Stopwatch.GetTimestamp();
        long fpsWindowStart = sessionStartTick;
        long previewLastTick = 0;
        int fpsFrames = 0;
        double latencySumMs = 0;
        int latencyFrames = 0;
        Stream stdout = decoder.Process.StandardOutput.BaseStream;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (buffered == _rawAccum.Length)
                    Array.Resize(ref _rawAccum, _rawAccum.Length * 2);

                int read = await stdout
                    .ReadAsync(_rawAccum.AsMemory(buffered), ct)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                buffered += read;
                if (buffered < frameBytes)
                    continue;

                // Keep only the newest complete frame if the decoder burst multiple frames.
                int numFrames = buffered / frameBytes;
                decoder.OnFramesDecoded(numFrames);
                long decodedTick = Stopwatch.GetTimestamp();
                int latestOffset = (numFrames - 1) * frameBytes;
                int remainder = buffered - numFrames * frameBytes;

                FrameTransform tf;
                lock (_transformLock)
                {
                    tf = _transform;
                }

                TimeSpan timestamp = Stopwatch.GetElapsedTime(sessionStartTick);
                if (decoder.OutputsNv12)
                    FrameProcessor.Nv12ToI420InPlace(
                        _rawAccum.AsSpan(latestOffset, frameBytes),
                        dims,
                        ref _nv12ScratchV
                    );
                ReadOnlySpan<byte> rawFrame = _rawAccum.AsSpan(latestOffset, frameBytes);
                ReadOnlySpan<byte> processed = _pipeline.ProcessFrame(
                    rawFrame,
                    dims,
                    tf,
                    timestamp,
                    out bool anyEffectApplied
                );

                long processedTick = Stopwatch.GetTimestamp();
                bool delivered = _videoSink.WriteFrame(processed);
                TraceFrame(
                    decodedTick,
                    processedTick,
                    Stopwatch.GetTimestamp(),
                    numFrames,
                    delivered
                );

                long arrival = 0;
                for (int i = 0; i < numFrames; i++)
                {
                    if (_packetArrivals.TryDequeue(out long a))
                        arrival = a;
                }
                if (arrival != 0)
                {
                    latencySumMs += Stopwatch.GetElapsedTime(arrival).TotalMilliseconds;
                    latencyFrames++;
                }

                fpsFrames += numFrames;
                double fpsElapsedSec = Stopwatch.GetElapsedTime(fpsWindowStart).TotalSeconds;
                if (fpsElapsedSec >= 1.0)
                {
                    double fps = fpsFrames / fpsElapsedSec;

                    fpsFrames = 0;
                    fpsWindowStart = Stopwatch.GetTimestamp();
                    LiveFpsChanged?.Invoke(fps);
                    if (latencyFrames > 0)
                        LiveLatencyMsChanged?.Invoke(latencySumMs / latencyFrames);
                    (latencySumMs, latencyFrames) = (0, 0);
                }

                long nowTick = Stopwatch.GetTimestamp();
                if (
                    PreviewFrameReady is not null
                    && _previewEnabled
                    && (
                        previewLastTick == 0
                        || Stopwatch.GetElapsedTime(previewLastTick, nowTick).TotalMilliseconds
                            >= 7.0
                    )
                )
                {
                    previewLastTick = nowTick;
                    const int previewMaxBytes = 960 * 960 * 4;
                    if (_previewBgra.Length < previewMaxBytes)
                        _previewBgra = new byte[previewMaxBytes];

                    // Overlays are drawn at preview resolution so 9 MB frames never get copied.
                    bool overlay = _pipeline.HasPreviewOverlay;
                    bool showProcessed = anyEffectApplied || overlay;
                    ReadOnlySpan<byte> previewSrc = showProcessed ? processed : rawFrame;
                    bool previewMirror = !showProcessed && tf.Mirror;
                    bool previewFlip = !showProcessed && tf.Flip180;

                    FrameDimensions previewSize;
                    if (overlay)
                    {
                        FrameDimensions previewDims = FrameProcessor.ComputePreviewDimensions(
                            dims,
                            960
                        );
                        int previewLen = previewDims.Yuv420Length;
                        if (_previewOverlayYuv.Length < previewLen)
                            _previewOverlayYuv = new byte[previewLen];

                        _previewOverlayScaler.TransformYuv420(
                            previewSrc,
                            dims,
                            _previewOverlayYuv,
                            previewDims,
                            FrameTransform.Identity
                        );
                        _pipeline.DrawPreviewOverlays(
                            _previewOverlayYuv.AsSpan(0, previewLen),
                            previewDims,
                            timestamp
                        );
                        previewSize = _previewConverter.Yuv420ToBgra32(
                            _previewOverlayYuv.AsSpan(0, previewLen),
                            previewDims,
                            _previewBgra,
                            mirror: false,
                            flip180: false,
                            960
                        );
                    }
                    else
                    {
                        if (_previewOverlayYuv.Length > 0)
                            _previewOverlayYuv = [];
                        previewSize = _previewConverter.Yuv420ToBgra32(
                            previewSrc,
                            dims,
                            _previewBgra,
                            previewMirror,
                            previewFlip,
                            960
                        );
                    }

                    if (previewSize.IsValid)
                    {
                        int byteCount = previewSize.Width * previewSize.Height * 4;
                        PreviewFrameReady?.Invoke(_previewBgra.AsSpan(0, byteCount), previewSize);
                    }
                }

                if (remainder > 0)
                    Buffer.BlockCopy(_rawAccum, numFrames * frameBytes, _rawAccum, 0, remainder);
                buffered = remainder;
            }
        }
        finally
        {
            _nv12ScratchV = [];
            _previewOverlayYuv = [];
            if (!_previewEnabled)
                _previewBgra = [];
        }
    }

    private static async Task DrainControlChannelAsync(
        NetworkStream stream,
        Channel<ControlCommand> channel,
        CancellationToken ct
    )
    {
        try
        {
            await foreach (
                ControlCommand cmd in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false)
            )
            {
                await stream.WriteAsync(cmd.Payload, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Expected on socket shutdown/cancel.
        }
    }

    internal static List<string> BuildServerArgs(StreamConfig config, string scid)
    {
        List<string> serverArgs =
        [
            "-s",
            config.Serial,
            "shell",
            "CLASSPATH=/data/local/tmp/scrcpy-server.jar",
            "app_process",
            "/",
            "com.genymobile.scrcpy.Server",
            config.ScrcpyVersion,
            $"scid={scid}",
            "log_level=info",
            "video=true",
            "audio=false",
            "control=true",
            "stay_awake=true",
            "tunnel_forward=true",
            "send_device_meta=false",
            "send_frame_meta=true",
            "send_stream_meta=true",
            "send_dummy_byte=true",
            "video_source=camera",
            $"video_codec={VideoPresets.NormalizeVideoCodec(config.VideoCodec)}",
            $"video_bit_rate={config.BitrateBps}",
        ];

        if (!string.IsNullOrWhiteSpace(config.VideoCodecOptions))
            serverArgs.Add($"video_codec_options={config.VideoCodecOptions}");

        if (!string.IsNullOrEmpty(config.CameraId))
            serverArgs.Add($"camera_id={config.CameraId}");
        else
            serverArgs.Add($"camera_facing={config.CameraFacing}");

        // scrcpy forbids combining camera_size with camera_ar or max_size.
        if (VideoPresets.TryParseExactSize(config.ResolutionPreset, out FrameDimensions exactSize))
        {
            serverArgs.Add($"camera_size={exactSize.Width}x{exactSize.Height}");
        }
        else
        {
            serverArgs.Add(
                config.AspectRatio == "native"
                    ? "camera_ar=sensor"
                    : $"camera_ar={config.AspectRatio}"
            );
            int maxSize = VideoPresets.PresetMaxSize(config.ResolutionPreset, config.AspectRatio);
            if (maxSize > 0)
                serverArgs.Add($"max_size={maxSize}");
        }

        if (config.TargetFps > 0)
        {
            serverArgs.Add($"camera_fps={config.TargetFps}");
            if (config.TargetFps > 60)
                serverArgs.Add("camera_high_speed=true");
        }

        if (!string.IsNullOrEmpty(config.CaptureOrientation) && config.CaptureOrientation != "0")
            serverArgs.Add($"capture_orientation={config.CaptureOrientation}");

        if (Math.Abs(config.InitialZoom - 1.0) > 0.005)
            serverArgs.Add(
                string.Create(CultureInfo.InvariantCulture, $"camera_zoom={config.InitialZoom:F2}")
            );

        if (config.InitialTorch)
            serverArgs.Add("camera_torch=true");

        return serverArgs;
    }

    private static async Task DrainServerStreamAsync(
        StreamReader reader,
        bool treatAllLinesAsError,
        Action<double> onZoom,
        Action<string> onErrorLine,
        CancellationToken ct
    )
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;

                Match m = ServerZoomRegex().Match(line);
                if (
                    m.Success
                    && double.TryParse(
                        m.Groups[1].Value,
                        CultureInfo.InvariantCulture,
                        out double z
                    )
                    && z > 0.0
                )
                {
                    onZoom(z);
                }

                string trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    if (
                        treatAllLinesAsError
                        || trimmed.Contains("ERROR:", StringComparison.Ordinal)
                        || trimmed.Contains("Exception", StringComparison.Ordinal)
                        || trimmed.Contains(
                            "Camera disconnected",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        onErrorLine(trimmed);
                    }
                }
            }
        }
        catch
        {
            // Ignore shutdown read cancellation.
        }
    }

    private static async Task DrainFfmpegErrorsAsync(
        Process ffmpegProc,
        Action<string> onErrorLine,
        CancellationToken ct
    )
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await ffmpegProc
                    .StandardError.ReadLineAsync(ct)
                    .ConfigureAwait(false);
                if (line is null)
                    break;
                string trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    onErrorLine(trimmed);
                }
            }
        }
        catch
        {
            // Ignore shutdown read cancellation.
        }
    }

    private static async Task<TcpClient> ConnectVideoAndReadDummyAsync(
        int port,
        Func<string> getErrorTail,
        Func<bool> hasServerExited,
        Task? serverErrTask,
        CancellationToken ct
    )
    {
        long startTick = Stopwatch.GetTimestamp();
        byte[] dummy = new byte[1];
        while (!ct.IsCancellationRequested)
        {
            if (Stopwatch.GetElapsedTime(startTick).TotalMilliseconds > 5000)
            {
                string tail = getErrorTail();
                throw new TimeoutException(
                    string.IsNullOrEmpty(tail)
                        ? "Timed out connecting to phone camera socket."
                        : tail
                );
            }

            if (hasServerExited())
            {
                if (serverErrTask is not null)
                    await Task.WhenAny(serverErrTask, Task.Delay(150, ct)).ConfigureAwait(false);
                string tail = getErrorTail();
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(tail) ? "Phone camera server exited unexpectedly." : tail
                );
            }

            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
                // adb forward accepts before Android's LocalServerSocket binds and EOFs immediately;
                // retrying through the 1-byte dummy handshake handles this cleanly.
                await ReadExactAsync(client.GetStream(), dummy, ct).ConfigureAwait(false);
                return client;
            }
            catch (Exception ex) when (ex is SocketException or EndOfStreamException or IOException)
            {
                client.Dispose();
                await Task.Delay(60, ct).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        throw new OperationCanceledException(ct);
    }

    private static async Task ReadExactAsync(
        Stream stream,
        Memory<byte> destination,
        CancellationToken ct
    )
    {
        int readTotal = 0;
        while (readTotal < destination.Length)
        {
            int n = await stream.ReadAsync(destination[readTotal..], ct).ConfigureAwait(false);
            if (n <= 0)
                throw new EndOfStreamException();
            readTotal += n;
        }
    }

    private static async Task RunSimpleProcessAsync(
        string fileName,
        string[] args,
        string fallbackError,
        CancellationToken ct
    )
    {
        ProcessStartInfo psi = ToolPaths.CreateStartInfo(fileName, args);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(fallbackError);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string err = (await errTask.ConfigureAwait(false)).Trim();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrEmpty(err) ? fallbackError : err);
    }

    private static int PickFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static long ZoomToStep(double zoom) =>
        (long)
            Math.Round(
                Math.Log(Math.Max(0.1, zoom)) / Math.Log(1.0625),
                MidpointRounding.AwayFromZero
            );

    private static bool DecrementIfPositive(ref int location)
    {
        while (true)
        {
            int current = Volatile.Read(ref location);
            if (current <= 0)
                return false;
            if (Interlocked.CompareExchange(ref location, current - 1, current) == current)
                return true;
        }
    }

    internal static string SelectBetterServerError(string current, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return current;

        string trimmed = candidate.Trim();
        if (
            trimmed.Length == 0
            || trimmed.StartsWith("at ", StringComparison.Ordinal)
            || trimmed.StartsWith("... ", StringComparison.Ordinal)
            || trimmed.StartsWith("Suppressed:", StringComparison.Ordinal)
        )
        {
            return current;
        }

        int curPrio = GetErrorPriority(current);
        int candPrio = GetErrorPriority(trimmed);

        string cleaned = trimmed.StartsWith("Caused by:", StringComparison.Ordinal)
            ? trimmed["Caused by:".Length..].Trim()
            : trimmed;

        if (
            string.IsNullOrEmpty(current)
            || candPrio > curPrio
            || (candPrio == curPrio && curPrio <= 1)
        )
            return cleaned;

        if (
            candPrio == 3
            && current.Contains("java.io.IOException", StringComparison.Ordinal)
            && !cleaned.Contains("java.io.IOException", StringComparison.Ordinal)
        )
        {
            return cleaned;
        }

        return current;
    }

    internal static bool IsTransientCameraBusyError(string error)
    {
        if (string.IsNullOrEmpty(error))
            return false;

        return error.Contains("CameraAccessException", StringComparison.OrdinalIgnoreCase)
            || error.Contains("CAMERA_IN_USE", StringComparison.OrdinalIgnoreCase)
            || error.Contains("MAX_CAMERAS_IN_USE", StringComparison.OrdinalIgnoreCase)
            || error.Contains(
                "system-wide limit for number of open cameras",
                StringComparison.OrdinalIgnoreCase
            )
            || error.Contains(
                "Unable to retrieve camera characteristics",
                StringComparison.OrdinalIgnoreCase
            )
            || error.Contains("already in use", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Higher-priority client", StringComparison.OrdinalIgnoreCase)
            || error.Contains("currently unavailable", StringComparison.OrdinalIgnoreCase)
            // While the phone's camera service restarts it lists no cameras for a second or two.
            || (
                error.Contains("Camera with id", StringComparison.OrdinalIgnoreCase)
                && error.Contains("not found", StringComparison.OrdinalIgnoreCase)
            );
    }

    // Only an encoder setup failure justifies retrying without codec options: dropping
    // operating-rate for anything else can leave the whole session at a lower frame rate.
    internal static bool IsEncoderConfigurationError(string error) =>
        !string.IsNullOrEmpty(error)
        && (
            error.Contains("encoder", StringComparison.OrdinalIgnoreCase)
            || error.Contains("MediaCodec", StringComparison.OrdinalIgnoreCase)
            || error.Contains("CodecException", StringComparison.OrdinalIgnoreCase)
            || error.Contains("codec option", StringComparison.OrdinalIgnoreCase)
        );

    internal static bool IsRecoverableCameraDisconnectError(string error)
    {
        if (string.IsNullOrEmpty(error))
            return false;

        return error.Contains("Camera disconnected", StringComparison.OrdinalIgnoreCase)
            || error.Contains("CAMERA_DISCONNECTED", StringComparison.OrdinalIgnoreCase)
            || error.Contains("CAMERA_ERROR", StringComparison.OrdinalIgnoreCase)
            || IsTransientCameraBusyError(error);
    }

    private static int GetErrorPriority(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return -1;

        if (
            line.Contains("CameraAccessException", StringComparison.Ordinal)
            || line.StartsWith("Caused by:", StringComparison.Ordinal)
        )
            return 3;

        if (
            line.Contains("Camera disconnected", StringComparison.Ordinal)
            || (
                line.Contains("ERROR:", StringComparison.Ordinal)
                && !line.Contains("Video encoding error", StringComparison.Ordinal)
            )
        )
            return 2;

        if (
            line.Contains("Exception", StringComparison.Ordinal)
            || line.Contains("WARN:", StringComparison.Ordinal)
            || line.Contains("ERROR:", StringComparison.Ordinal)
        )
            return 1;

        return 0;
    }

    private static void StopServerProcess(Process? proc, int gracefulWaitMs = 1500)
    {
        if (proc is null)
            return;

        try
        {
            if (!proc.HasExited)
            {
                long waitStart = Stopwatch.GetTimestamp();
                if (proc.WaitForExit(gracefulWaitMs))
                {
                    proc.Dispose();
                    return;
                }
            }
            else
            {
                proc.Dispose();
                return;
            }
        }
        catch
        {
            // Fall back to hard kill below.
        }

        KillProcess(proc);
    }

    private static void KillProcess(Process? proc)
    {
        if (proc is null)
            return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
        finally
        {
            proc.Dispose();
        }
    }
}

/// <summary>The decoder accepted packets for seconds without producing a single frame.</summary>
internal sealed class DecoderStalledException(string message) : Exception(message);
