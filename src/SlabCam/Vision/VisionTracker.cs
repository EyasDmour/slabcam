using System.Diagnostics;
using SlabCam.Effects;
using SlabCam.Models;

namespace SlabCam.Vision;

/// <summary>
/// Runs face and hand detection on its own thread, a few times a second, on copies of the frames
/// the video thread submits. The video thread never waits: effects read <see cref="Latest"/>.
/// Once a face is found, later runs search only around it, which is several times cheaper.
/// </summary>
public sealed partial class VisionTracker : IDisposable, ITunable
{
    public static readonly TimeSpan MaxResultAge = TimeSpan.FromSeconds(1);

    // A whole-frame search now and then picks up a new or bigger face while one is followed.
    private static readonly TimeSpan FullSearchInterval = TimeSpan.FromSeconds(2);

    // Room, in face sizes on each side, for the head to move between runs and stay in the region.
    private const float FollowMargin = 0.75f;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private byte[] _frame = [];
    private FrameDimensions _frameDims;
    private TimeSpan _frameTimestamp;
    private VisionNeeds _frameNeeds;
    private TimeSpan? _lastSubmitted;
    private bool _busy;
    private bool _unloadRequested;
    private bool _failed;
    private bool _disposed;
    private Thread? _worker;
    private VisionResult _latest = VisionResult.Empty;
    private TimeSpan? _lastFullSearch;

    private readonly TuningParameter _rate = new(
        "vision.rate",
        nameof(Labels.TuneDetectionRate),
        1,
        30,
        10,
        "0",
        common: true,
        step: 1
    );
    private readonly TuningParameter _resolution = new(
        "vision.resolution",
        nameof(Labels.TuneDetectionResolution),
        FaceDetector.MinInputSize,
        FaceDetector.MaxInputSize,
        128,
        "0 px",
        common: true,
        step: 32
    );
    private readonly TuningParameter _faceScore = new(
        "vision.faceScore",
        nameof(Labels.TuneFaceConfidence),
        0.2,
        0.99,
        0.6
    );
    private readonly TuningParameter _handScore = new(
        "vision.handScore",
        nameof(Labels.TuneHandConfidence),
        0.2,
        0.99,
        0.6
    );

    public TuningGroup Tuning =>
        field ??= new(nameof(Labels.TuneTracking), [_rate, _resolution, _faceScore, _handScore]);

    public VisionResult Latest => Volatile.Read(ref _latest);

    /// <summary>Raised once, on the tracker thread, if detection cannot start.</summary>
    public event Action<Exception>? Failed;

    internal void Publish(VisionResult result) => Volatile.Write(ref _latest, result);

    partial void TraceRun(
        VisionNeeds needs,
        double faceMs,
        double handMs,
        bool followed,
        VisionResult result
    );

    partial void TraceFailed(Exception error);

    /// <summary>Called on the video thread; copies the frame only when the worker is idle and due.</summary>
    public void Submit(
        ReadOnlySpan<byte> i420,
        FrameDimensions dims,
        TimeSpan timestamp,
        VisionNeeds needs
    )
    {
        lock (_gate)
        {
            // A timestamp going backwards means a new session started.
            if (
                _busy
                || _failed
                || _disposed
                || (
                    _lastSubmitted is { } last
                    && timestamp >= last
                    && (timestamp - last).TotalSeconds < 1 / _rate.Value
                )
            )
                return;

            if (_frame.Length < dims.Yuv420Length)
                _frame = new byte[dims.Yuv420Length];
            i420[..dims.Yuv420Length].CopyTo(_frame);
            (_frameDims, _frameTimestamp, _frameNeeds) = (dims, timestamp, needs);
            _lastSubmitted = timestamp;
            _unloadRequested = false;
            _busy = true;
            if (_worker is null)
            {
                _worker = new Thread(Run) { IsBackground = true, Name = "SlabCam vision" };
                _worker.Start();
            }
        }
        _wake.Release();
    }

    private void Run()
    {
        FaceDetector? faces = null;
        PalmDetector? palms = null;
        try
        {
            while (true)
            {
                _wake.Wait();
                if (Volatile.Read(ref _disposed))
                    return;

                bool unload;
                bool busy;
                lock (_gate)
                {
                    unload = _unloadRequested;
                    busy = _busy;
                    if (unload)
                    {
                        _unloadRequested = false;
                        if (!busy)
                            _frame = [];
                    }
                }

                if (unload)
                {
                    faces?.Dispose();
                    faces = null;
                    palms?.Dispose();
                    palms = null;
                    _lastFullSearch = null;
                    if (!busy)
                        continue;
                }

                ReadOnlySpan<byte> frame = _frame.AsSpan(0, _frameDims.Yuv420Length);
                long start = Stopwatch.GetTimestamp();
                bool followed = false;
                List<Face> foundFaces = [];
                if (_frameNeeds.HasFlag(VisionNeeds.Faces))
                {
                    faces ??= new FaceDetector();
                    if (
                        FollowRegion(Latest, _frameDims, _frameTimestamp, _lastFullSearch) is
                        { } region
                    )
                    {
                        foundFaces = faces.Detect(
                            frame,
                            _frameDims,
                            _faceScore.F,
                            (int)_resolution.Value,
                            region
                        );
                        followed = foundFaces.Count > 0;
                    }
                    // Lost, or not followed yet: search the whole frame.
                    if (!followed)
                    {
                        foundFaces = faces.Detect(
                            frame,
                            _frameDims,
                            _faceScore.F,
                            (int)_resolution.Value
                        );
                        _lastFullSearch = _frameTimestamp;
                    }
                }
                long facesDone = Stopwatch.GetTimestamp();
                List<Hand> foundHands = _frameNeeds.HasFlag(VisionNeeds.Hands)
                    ? (palms ??= new PalmDetector()).Detect(frame, _frameDims, _handScore.F)
                    : [];

                var result = new VisionResult(_frameTimestamp, _frameDims, foundFaces, foundHands);
                Publish(result);
                TraceRun(
                    _frameNeeds,
                    Stopwatch.GetElapsedTime(start, facesDone).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(facesDone).TotalMilliseconds,
                    followed,
                    result
                );
                lock (_gate)
                    _busy = false;
            }
        }
        catch (Exception ex)
        {
            // Tracking is optional: if the runtime or a model fails to load, the effects see no
            // faces and the UI says why.
            TraceFailed(ex);
            Failed?.Invoke(ex);
            lock (_gate)
                _failed = true;
        }
        finally
        {
            faces?.Dispose();
            palms?.Dispose();
        }
    }

    /// <summary>
    /// Where to look for the face next: a square around the last one, where it fills much more
    /// of the detector's input than in the whole frame. Null means search the whole frame: there
    /// is no recent face, or a whole-frame search is due to pick up anyone new.
    /// </summary>
    internal static NormRect? FollowRegion(
        VisionResult last,
        FrameDimensions dims,
        TimeSpan now,
        TimeSpan? lastFullSearch
    )
    {
        if (
            last.FaceFor(new EffectFrameContext(dims, now)) is not { } face
            || lastFullSearch is not { } full
            || now - full >= FullSearchInterval
        )
            return null;

        // Square in pixels, like the detector's input, so none of it is wasted on padding.
        float side =
            Math.Max(face.Box.W * dims.Width, face.Box.H * dims.Height) * (1 + 2 * FollowMargin);
        float w = side / dims.Width;
        float h = side / dims.Height;
        return new NormRect(face.Box.Center.X - w / 2, face.Box.Center.Y - h / 2, w, h);
    }

    public void Unload()
    {
        bool wake;
        lock (_gate)
        {
            if (_disposed)
                return;
            _unloadRequested = true;
            _lastSubmitted = null;
            _lastFullSearch = null;
            Publish(VisionResult.Empty);
            if (!_busy)
                _frame = [];
            wake = _worker is not null;
        }
        if (wake)
            _wake.Release();
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        _wake.Release();
    }
}
