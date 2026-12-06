using System.Buffers.Binary;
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
        bool DropCodecOptions = false
    );

    private const int MaxStartupRetries = 2;
    private const int MaxMidStreamReconnects = 3;
    private const double HealthySessionSeconds = 10.0;

    [GeneratedRegex(@"Set camera zoom:\s*([0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex ServerZoomRegex();

    private readonly EffectPipeline _pipeline;
    private readonly FrameProcessor _previewConverter = new();
    private readonly IVideoSink _videoSink;
    private readonly object _transformLock = new();
    private readonly object _previewLock = new();

    private FrameTransform _transform = FrameTransform.Identity;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private Channel<ControlCommand>? _controlChannel;

    private string? _adbBin;
    private string? _activeSerial;
    private int _forwardPort;
    private FrameDimensions _openSinkDims;
    private string _openSinkDevice = string.Empty;
    private double _currentZoom = 1.0;
    private bool _currentTorch;
    private long _targetZoomStep;
    private int _pendingZoomEchoes;
    private bool _atZoomMin;
    private bool _atZoomMax;
    private double _zoomMin = 0.6;
    private double _zoomMax = 30.0;

    private byte[] _rawAccum = [];
    private byte[] _previewWriteYuv = [];
    private byte[] _previewMailboxYuv = [];
    private byte[] _previewWorkerYuv = [];
    private FrameDimensions _previewMailboxDims;
    private bool _previewMailboxMirror;
    private bool _previewMailboxFlip;
    private bool _hasPreviewMailbox;
    private byte[] _previewBgra = [];

    public StreamSession(EffectPipeline pipeline, IVideoSink? sink = null)
    {
        _pipeline = pipeline;
        _videoSink = sink ?? VideoSinkFactory.CreatePlatformSink();
    }

    public event Action<FrameDimensions>? StreamStarted;
    public event Action? StreamStopped;
    public event Action<string>? StreamError;
    public event Action<double>? LiveFpsChanged;
    public event Action<double>? LiveBandwidthMbpsChanged;
    public event Action<double>? ZoomSynced;
    public event PreviewFrameHandler? PreviewFrameReady;

    public bool IsRunning => _runTask is { IsCompleted: false };

    public void UpdateLiveTransform(FrameTransform transform)
    {
        lock (_transformLock)
        {
            _transform = transform;
        }
    }

    public void Start(StreamConfig config)
    {
        if (IsRunning)
            throw new InvalidOperationException("StreamSession is already running.");

        _cts = new CancellationTokenSource();
        _controlChannel = Channel.CreateUnbounded<ControlCommand>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false }
        );

        _zoomMin = Math.Max(0.1, config.ZoomMin);
        _zoomMax = Math.Max(_zoomMin, config.ZoomMax);
        double clamped = Math.Clamp(config.InitialZoom, _zoomMin, _zoomMax);
        _currentZoom = clamped;
        _currentTorch = config.InitialTorch;
        _openSinkDims = default;
        _openSinkDevice = string.Empty;
        _targetZoomStep = ZoomToStep(clamped);
        Interlocked.Exchange(ref _pendingZoomEchoes, 0);
        _atZoomMin = clamped <= _zoomMin + 0.005;
        _atZoomMax = clamped >= _zoomMax - 0.005;

        _runTask = Task.Run(() => RunAsync(config, _cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts is null)
            return;

        await _cts.CancelAsync().ConfigureAwait(false);
        _controlChannel?.Writer.TryComplete();

        if (_runTask is not null)
        {
            try
            {
                await _runTask.ConfigureAwait(false);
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

        _cts.Dispose();
        _cts = null;
        _runTask = null;
        _controlChannel = null;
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

        byte msgType = delta > 0 ? (byte)0x13 : (byte)0x14;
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
        if (_controlChannel is null || _cts is null || _cts.IsCancellationRequested)
            return;

        byte[] payload = [0x12, enabled ? (byte)1 : (byte)0];
        _controlChannel.Writer.TryWrite(new ControlCommand(payload));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            DiagLog.Info("StreamSession", "RunAsync cancelled cleanly.");
        }
        finally
        {
            _videoSink.Close();
            _openSinkDims = default;
            _openSinkDevice = string.Empty;
            StreamStopped?.Invoke();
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
        Process? ffmpegProc = null;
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
                DiagLog.Warn(
                    "StreamSession",
                    $"Mid-stream camera eviction ({errTail}); auto-reconnecting in 1400ms..."
                );
                return new AttemptResult(true, 1400, wasHealthy);
            }

            if (!sessionOpened && IsTransientCameraBusyError(errTail))
            {
                if (hasPriorReconnect && allowReconnect)
                {
                    DiagLog.Warn(
                        "StreamSession",
                        $"Camera still busy during reconnect ({errTail}); retrying in 1200ms..."
                    );
                    return new AttemptResult(true, 1200, false);
                }

                if (allowStartupRetry)
                {
                    int delayMs = attempt == 0 ? 700 : 1500;
                    DiagLog.Warn(
                        "StreamSession",
                        $"Transient camera-busy startup failure ({errTail}); retrying in {delayMs}ms..."
                    );
                    return new AttemptResult(true, delayMs, false);
                }
            }

            if (
                !sessionOpened
                && !string.IsNullOrEmpty(config.VideoCodecOptions)
                && !IsTransientCameraBusyError(errTail)
            )
            {
                DiagLog.Warn(
                    "StreamSession",
                    $"Startup failed with encoder hints ({config.VideoCodecOptions}): {errTail}; retrying once without them..."
                );
                return new AttemptResult(true, 500, false, DropCodecOptions: true);
            }

            string logLabel =
                ex is EndOfStreamException ? "EndOfStreamException" : "RunAttempt exception";
            DiagLog.Error("StreamSession", $"{logLabel} errTail={errTail}", ex);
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
            DiagLog.Info(
                "StreamSession",
                $"RunAttempt[{attempt}] start serial={config.Serial} codec={VideoPresets.NormalizeVideoCodec(config.VideoCodec)} "
                    + $"camId={config.CameraId} facing={config.CameraFacing} ar={config.AspectRatio} preset={config.ResolutionPreset} "
                    + $"fps={config.TargetFps} bitrate={config.BitrateBps} codecOpts={config.VideoCodecOptions ?? "<none>"} "
                    + $"orient={config.CaptureOrientation} zoom={config.InitialZoom:F2} vdev={config.VirtualDevice}"
            );

            long pushT0 = Stopwatch.GetTimestamp();
            var jarInfo = new FileInfo(serverJar);
            await RunSimpleProcessAsync(
                    adbBin,
                    ["-s", config.Serial, "push", serverJar, "/data/local/tmp/scrcpy-server.jar"],
                    "adb push failed.",
                    ct
                )
                .ConfigureAwait(false);
            DiagLog.Info(
                "StreamSession",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"adb push ok ({jarInfo.Length} bytes) in {Stopwatch.GetElapsedTime(pushT0).TotalMilliseconds:F1}ms for {config.Serial}"
                )
            );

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
            DiagLog.Info(
                "StreamSession",
                $"Launching scrcpy-server: {string.Join(' ', serverArgs)}"
            );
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
            DiagLog.Info(
                "StreamSession",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Video & control sockets connected on port {port} in {Stopwatch.GetElapsedTime(connectT0).TotalMilliseconds:F1}ms"
                )
            );

            string videoCodec = VideoPresets.NormalizeVideoCodec(config.VideoCodec);
            bool useIvf = VideoPresets.UsesIvfMuxing(videoCodec);
            const int IvfFileHeaderSize = 32;
            const int IvfFrameHeaderSize = 12;

            byte[] headerBuf = new byte[12];
            await ReadExactAsync(videoStream, headerBuf.AsMemory(0, 4), ct).ConfigureAwait(false);
            uint receivedCodecId = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(0, 4));
            DiagLog.Info(
                "StreamSession",
                $"Received codec header 0x{receivedCodecId:x8} (expected 0x{VideoPresets.ScrcpyCodecId(videoCodec):x8} for {videoCodec})"
            );
            if (receivedCodecId != VideoPresets.ScrcpyCodecId(videoCodec))
                throw new InvalidOperationException(
                    $"Unexpected scrcpy video codec header (0x{receivedCodecId:x8})."
                );

            FrameDimensions streamDims = default;
            byte[] pktBuf = new byte[1024 * 1024];
            Task? decodeTask = null;
            ulong ivfFrameIndex = 0;
            long bwWindowStart = Stopwatch.GetTimestamp();
            long bwBytes = 0;
            long lastPktTick = 0;
            int pktCount = 0;
            int pktMaxSize = 0;
            double pktMaxGapMs = 0;

            while (!ct.IsCancellationRequested)
            {
                await ReadExactAsync(videoStream, headerBuf, ct).ConfigureAwait(false);
                uint w0 = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(0, 4));
                uint w1 = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(4, 4));
                uint w2 = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(8, 4));
                bool isSession = (w0 & 0x80000000u) != 0;

                if (isSession)
                {
                    int w = (int)w1;
                    int h = (int)w2;
                    DiagLog.Info(
                        "StreamSession",
                        $"Session resolution packet: {w}x{h} (prev={streamDims.Width}x{streamDims.Height} sinkOpen={_videoSink.IsOpen})"
                    );
                    if (w <= 0 || h <= 0 || w > 8192 || h > 8192)
                        throw new InvalidOperationException(
                            $"Invalid camera session resolution: {w}x{h}"
                        );

                    if (
                        !_videoSink.IsOpen
                        || _openSinkDims.Width != w
                        || _openSinkDims.Height != h
                        || _openSinkDevice != config.VirtualDevice
                    )
                    {
                        double sinkFps = config.TargetFps > 0 ? config.TargetFps : 30.0;
                        if (
                            !_videoSink.Open(
                                config.VirtualDevice,
                                w,
                                h,
                                sinkFps,
                                out string? sinkErr
                            )
                        )
                            throw new InvalidOperationException(
                                sinkErr ?? "Failed to open virtual camera sink."
                            );

                        _openSinkDims = new FrameDimensions(w, h);
                        _openSinkDevice = config.VirtualDevice;
                    }

                    if (!sessionOpened || streamDims.Width != w || streamDims.Height != h)
                    {
                        sessionOpened = true;
                        openedAtTick = Stopwatch.GetTimestamp();
                        streamDims = new FrameDimensions(w, h);
                        if (ffmpegProc is null)
                        {
                            ffmpegProc = StartFfmpegDecoder(ffmpegBin, videoCodec);
                            ffmpegErrTask = DrainFfmpegErrorsAsync(
                                ffmpegProc,
                                UpdateErrorTail,
                                attemptCt
                            );
                            decodeTask = Task.Run(
                                () => ReadDecodedFramesAsync(ffmpegProc, streamDims, attemptCt),
                                attemptCt
                            );

                            if (useIvf)
                            {
                                byte[] ivfHeader = new byte[IvfFileHeaderSize];
                                double sinkFps = config.TargetFps > 0 ? config.TargetFps : 30.0;
                                WriteIvfFileHeader(
                                    ivfHeader,
                                    "AV01",
                                    w,
                                    h,
                                    (uint)Math.Max(1, (int)Math.Round(sinkFps))
                                );
                                await ffmpegProc
                                    .StandardInput.BaseStream.WriteAsync(ivfHeader, ct)
                                    .ConfigureAwait(false);
                                await ffmpegProc
                                    .StandardInput.BaseStream.FlushAsync(ct)
                                    .ConfigureAwait(false);
                            }
                        }

                        StreamStarted?.Invoke(streamDims);
                    }
                }
                else
                {
                    int pktSize = (int)w2;
                    if (pktSize < 0 || pktSize > 32 * 1024 * 1024)
                        throw new InvalidOperationException(
                            $"Corrupt video packet size ({pktSize} bytes)."
                        );

                    int headerOffset = useIvf ? IvfFrameHeaderSize : 0;
                    if (headerOffset + pktSize > pktBuf.Length)
                        pktBuf = new byte[headerOffset + pktSize];

                    if (pktSize > 0)
                    {
                        await ReadExactAsync(
                                videoStream,
                                pktBuf.AsMemory(headerOffset, pktSize),
                                ct
                            )
                            .ConfigureAwait(false);
                        long nowPkt = Stopwatch.GetTimestamp();
                        if (lastPktTick != 0)
                        {
                            double gap = Stopwatch
                                .GetElapsedTime(lastPktTick, nowPkt)
                                .TotalMilliseconds;
                            if (gap > pktMaxGapMs)
                                pktMaxGapMs = gap;
                            if (gap > 150.0)
                            {
                                DiagLog.Warn(
                                    "StreamSession",
                                    string.Create(
                                        CultureInfo.InvariantCulture,
                                        $"Large packet gap: {gap:F1}ms size={pktSize}"
                                    )
                                );
                            }
                        }
                        lastPktTick = nowPkt;
                        pktCount++;
                        if (pktSize > pktMaxSize)
                            pktMaxSize = pktSize;
                        bwBytes += pktSize;
                        double bwElapsedSec = Stopwatch
                            .GetElapsedTime(bwWindowStart, nowPkt)
                            .TotalSeconds;
                        if (bwElapsedSec >= 1.0)
                        {
                            double mbps = (bwBytes * 8.0) / (bwElapsedSec * 1_000_000.0);
                            DiagLog.Info(
                                "StreamSession",
                                string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"In 1s: pkts={pktCount} ({pktCount / bwElapsedSec:F1}/s) {mbps:F2} Mbps maxPkt={pktMaxSize}B maxGap={pktMaxGapMs:F1}ms"
                                )
                            );
                            bwBytes = 0;
                            pktCount = 0;
                            pktMaxSize = 0;
                            pktMaxGapMs = 0;
                            bwWindowStart = nowPkt;
                            LiveBandwidthMbpsChanged?.Invoke(mbps);
                        }

                        if (ffmpegProc is { HasExited: false })
                        {
                            if (useIvf)
                            {
                                // Android MediaCodec AV1 emits a 4-byte av1C config packet (0x81...)
                                // first; strip it because libdav1d expects raw AV1 OBUs inside IVF.
                                int strip = GetAv1ConfigHeaderStripLength(
                                    pktBuf.AsSpan(headerOffset, pktSize)
                                );
                                int payloadLen = pktSize - strip;
                                if (payloadLen > 0)
                                {
                                    WriteIvfFrameHeader(
                                        pktBuf.AsSpan(strip, IvfFrameHeaderSize),
                                        payloadLen,
                                        ivfFrameIndex++
                                    );
                                    await ffmpegProc
                                        .StandardInput.BaseStream.WriteAsync(
                                            pktBuf.AsMemory(strip, IvfFrameHeaderSize + payloadLen),
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    await ffmpegProc
                                        .StandardInput.BaseStream.FlushAsync(ct)
                                        .ConfigureAwait(false);
                                }
                            }
                            else
                            {
                                await ffmpegProc
                                    .StandardInput.BaseStream.WriteAsync(
                                        pktBuf.AsMemory(0, pktSize),
                                        ct
                                    )
                                    .ConfigureAwait(false);
                                await ffmpegProc
                                    .StandardInput.BaseStream.FlushAsync(ct)
                                    .ConfigureAwait(false);
                            }
                        }
                        else if (ffmpegProc is { HasExited: true })
                        {
                            DiagLog.Error(
                                "StreamSession",
                                $"ffmpeg decoder exited unexpectedly with code {ffmpegProc.ExitCode}"
                            );
                            throw new InvalidOperationException(
                                $"ffmpeg decoder exited unexpectedly (code {ffmpegProc.ExitCode})."
                            );
                        }
                    }
                }
            }

            if (decodeTask is not null)
                await decodeTask.ConfigureAwait(false);

            bool wasHealthy =
                sessionOpened
                && openedAtTick != 0
                && Stopwatch.GetElapsedTime(openedAtTick).TotalSeconds >= HealthySessionSeconds;
            return new AttemptResult(false, 0, wasHealthy);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            DiagLog.Info("StreamSession", "RunAttempt cancelled cleanly.");
            return new AttemptResult(false, 0, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return await HandleAttemptFailureAsync(ex).ConfigureAwait(false);
        }
        finally
        {
            DiagLog.Info("StreamSession", $"RunAttempt[{attempt}] finally teardown...");
            await attemptCts.CancelAsync().ConfigureAwait(false);
            _pipeline.ResetAll();
            controlClient?.Dispose();
            videoClient?.Dispose();
            KillProcess(ffmpegProc);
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

    private async Task ReadDecodedFramesAsync(
        Process ffmpegProc,
        FrameDimensions dims,
        CancellationToken ct
    )
    {
        int frameBytes = dims.Yuv420Length;
        if (_rawAccum.Length < frameBytes * 2)
            _rawAccum = new byte[frameBytes * 2];

        lock (_previewLock)
        {
            _hasPreviewMailbox = false;
            _previewMailboxDims = default;
        }

        using var previewSignal = new SemaphoreSlim(0, 1);
        using var previewCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task previewTask = Task.Run(
            () => RunPreviewWorkerAsync(previewSignal, previewCts.Token),
            CancellationToken.None
        );

        int buffered = 0;
        long sessionStartTick = Stopwatch.GetTimestamp();
        long fpsWindowStart = sessionStartTick;
        long previewLastTick = 0;
        int fpsFrames = 0;
        int burstDropped = 0;
        int sinkFails = 0;
        Stream stdout = ffmpegProc.StandardOutput.BaseStream;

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
                    DiagLog.Warn(
                        "StreamSession",
                        $"ffmpeg stdout EOF (buffered={buffered} frameBytes={frameBytes})"
                    );
                    break;
                }

                buffered += read;
                if (buffered < frameBytes)
                    continue;

                // Keep only the newest complete frame if the decoder burst multiple frames.
                int numFrames = buffered / frameBytes;
                if (numFrames > 1)
                    burstDropped += numFrames - 1;
                int latestOffset = (numFrames - 1) * frameBytes;
                int remainder = buffered - numFrames * frameBytes;

                FrameTransform tf;
                lock (_transformLock)
                {
                    tf = _transform;
                }

                TimeSpan timestamp = Stopwatch.GetElapsedTime(sessionStartTick);
                ReadOnlySpan<byte> rawFrame = _rawAccum.AsSpan(latestOffset, frameBytes);
                ReadOnlySpan<byte> processed = _pipeline.ProcessFrame(
                    rawFrame,
                    dims,
                    tf,
                    timestamp,
                    out bool anyEffectApplied
                );

                if (!_videoSink.WriteFrame(processed))
                    sinkFails++;

                fpsFrames += numFrames;
                double fpsElapsedSec = Stopwatch.GetElapsedTime(fpsWindowStart).TotalSeconds;
                if (fpsElapsedSec >= 1.0)
                {
                    double fps = fpsFrames / fpsElapsedSec;
                    DiagLog.Info(
                        "StreamSession",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Decode 1s: frames={fpsFrames} ({fps:F1}fps) burstDropped={burstDropped} sinkFails={sinkFails} dims={dims.Width}x{dims.Height}"
                        )
                    );
                    fpsFrames = 0;
                    burstDropped = 0;
                    sinkFails = 0;
                    fpsWindowStart = Stopwatch.GetTimestamp();
                    LiveFpsChanged?.Invoke(fps);
                }

                long nowTick = Stopwatch.GetTimestamp();
                if (
                    PreviewFrameReady is not null
                    && (
                        previewLastTick == 0
                        || Stopwatch.GetElapsedTime(previewLastTick, nowTick).TotalMilliseconds
                            >= 7.0
                    )
                )
                {
                    previewLastTick = nowTick;
                    ReadOnlySpan<byte> previewSrc = anyEffectApplied ? processed : rawFrame;
                    bool previewMirror = !anyEffectApplied && tf.Mirror;
                    bool previewFlip = !anyEffectApplied && tf.Flip180;

                    if (_previewWriteYuv.Length < frameBytes)
                        _previewWriteYuv = new byte[frameBytes];
                    previewSrc[..frameBytes].CopyTo(_previewWriteYuv);

                    // Non-blocking triple-buffered mailbox: swaps write buffer with latest mailbox
                    // without waiting for preview UI conversion to finish.
                    bool shouldSignal;
                    lock (_previewLock)
                    {
                        (_previewWriteYuv, _previewMailboxYuv) = (
                            _previewMailboxYuv,
                            _previewWriteYuv
                        );
                        _previewMailboxDims = dims;
                        _previewMailboxMirror = previewMirror;
                        _previewMailboxFlip = previewFlip;
                        shouldSignal = !_hasPreviewMailbox;
                        _hasPreviewMailbox = true;
                    }

                    if (shouldSignal)
                        previewSignal.Release();
                }

                if (remainder > 0)
                    Buffer.BlockCopy(_rawAccum, numFrames * frameBytes, _rawAccum, 0, remainder);
                buffered = remainder;
            }
        }
        finally
        {
            previewCts.Cancel();
            try
            {
                await previewTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore preview worker shutdown errors.
            }
        }
    }

    private async Task RunPreviewWorkerAsync(SemaphoreSlim signal, CancellationToken ct)
    {
        const int previewMaxBytes = 960 * 960 * 4;
        if (_previewBgra.Length < previewMaxBytes)
            _previewBgra = new byte[previewMaxBytes];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await signal.WaitAsync(ct).ConfigureAwait(false);

                FrameDimensions srcDims;
                bool mirror;
                bool flip;
                lock (_previewLock)
                {
                    if (!_hasPreviewMailbox || !_previewMailboxDims.IsValid)
                        continue;

                    srcDims = _previewMailboxDims;
                    mirror = _previewMailboxMirror;
                    flip = _previewMailboxFlip;
                    _hasPreviewMailbox = false;
                    (_previewWorkerYuv, _previewMailboxYuv) = (
                        _previewMailboxYuv,
                        _previewWorkerYuv
                    );
                }

                int srcLen = srcDims.Yuv420Length;
                if (_previewWorkerYuv.Length < srcLen)
                    continue;

                FrameDimensions previewSize = _previewConverter.Yuv420ToBgra32(
                    _previewWorkerYuv.AsSpan(0, srcLen),
                    srcDims,
                    _previewBgra,
                    mirror,
                    flip,
                    960
                );

                if (previewSize.IsValid)
                {
                    int byteCount = previewSize.Width * previewSize.Height * 4;
                    PreviewFrameReady?.Invoke(_previewBgra.AsSpan(0, byteCount), previewSize);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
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

        if (config.CaptureOrientation != 0)
            serverArgs.Add($"capture_orientation={config.CaptureOrientation}");

        if (Math.Abs(config.InitialZoom - 1.0) > 0.005)
            serverArgs.Add(
                string.Create(CultureInfo.InvariantCulture, $"camera_zoom={config.InitialZoom:F2}")
            );

        if (config.InitialTorch)
            serverArgs.Add("camera_torch=true");

        return serverArgs;
    }

    internal static int GetAv1ConfigHeaderStripLength(ReadOnlySpan<byte> packet) =>
        packet.Length >= 4 && packet[0] == 0x81 ? 4 : 0;

    internal static void WriteIvfFileHeader(
        Span<byte> dst,
        string fourCc,
        int width,
        int height,
        uint fps
    )
    {
        dst[0] = (byte)'D';
        dst[1] = (byte)'K';
        dst[2] = (byte)'I';
        dst[3] = (byte)'F';
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), 32);
        Encoding.ASCII.GetBytes(fourCc.AsSpan(0, 4), dst.Slice(8, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(
            dst.Slice(12, 2),
            (ushort)Math.Clamp(width, 1, ushort.MaxValue)
        );
        BinaryPrimitives.WriteUInt16LittleEndian(
            dst.Slice(14, 2),
            (ushort)Math.Clamp(height, 1, ushort.MaxValue)
        );
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(16, 4), Math.Max(1u, fps));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(20, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(24, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(28, 4), 0u);
    }

    internal static void WriteIvfFrameHeader(Span<byte> dst, int frameSize, ulong pts)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), (uint)frameSize);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(4, 8), pts);
    }

    private static Process StartFfmpegDecoder(string ffmpegBin, string videoCodec)
    {
        string inputFormat = VideoPresets.FfmpegInputFormat(videoCodec);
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
            "-f",
            inputFormat,
            "-i",
            "pipe:0",
            "-fps_mode",
            "passthrough",
        ];

        if (VideoPresets.UsesIvfMuxing(videoCodec))
        {
            args.Add("-enc_time_base");
            args.Add("demux");
        }

        args.AddRange(["-f", "rawvideo", "-pix_fmt", "yuv420p", "-flush_packets", "1", "pipe:1"]);

        ProcessStartInfo psi = ToolPaths.CreateStartInfo(ffmpegBin, args);
        psi.RedirectStandardInput = true;
        Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg video decoder.");
        if (OperatingSystem.IsLinux())
        {
            TryExpandLinuxPipeBuffer(proc.StandardInput.BaseStream, 256 * 1024);
            TryExpandLinuxPipeBuffer(proc.StandardOutput.BaseStream, 1024 * 1024);
        }
        return proc;
    }

    private const int LinuxFSetPipeSz = 1031;

    [SupportedOSPlatform("linux")]
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int LinuxFcntl(int fd, int cmd, int arg);

    [SupportedOSPlatform("linux")]
    private static void TryExpandLinuxPipeBuffer(Stream stream, int sizeBytes)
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
        catch
        {
            // Best-effort pipe buffer tuning; falls back to OS default if capped.
        }
        finally
        {
            if (refAdded)
                fs.SafeFileHandle.DangerousRelease();
        }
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
                    DiagLog.Info(treatAllLinesAsError ? "scrcpy-err" : "scrcpy-out", trimmed);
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
                    DiagLog.Warn("ffmpeg-err", trimmed);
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
            || error.Contains("already in use", StringComparison.OrdinalIgnoreCase);
    }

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
                    DiagLog.Info(
                        "StreamSession",
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"scrcpy-server exited gracefully in {Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds:F0}ms (code={proc.ExitCode})"
                        )
                    );
                    proc.Dispose();
                    return;
                }

                DiagLog.Warn(
                    "StreamSession",
                    $"scrcpy-server did not exit within {gracefulWaitMs}ms; forcing process tree kill."
                );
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
