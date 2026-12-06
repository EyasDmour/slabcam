using SlabCam.Discovery;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Sinks;
using SlabCam.Streaming;

namespace SlabCam.Cli;

public static class LiveSmokeTestRunner
{
    public static async Task<int> RunAsync()
    {
        var discovery = new AdbDiscoveryService();
        IReadOnlyList<DeviceInfo> devices = await discovery.ListDevicesAsync();
        DeviceInfo? ready = devices.FirstOrDefault(d => d.State == "device");
        if (ready is null)
        {
            Console.Error.WriteLine("No ready ADB device found for live smoke test.");
            return 1;
        }

        Console.WriteLine($"Selected device: {ready.Serial} ({ready.Model})");

        var virtualSetup = new PlatformVirtualCameraSetup();
        (bool ok, string devPath, string? err) = await virtualSetup.EnsureVirtualDeviceAsync();
        if (!ok || string.IsNullOrEmpty(devPath))
        {
            Console.Error.WriteLine(err ?? "No virtual camera device available.");
            return 1;
        }

        string scrcpyVersion = await discovery.GetScrcpyVersionAsync();
        var spin = new SpinThatShitEffect();
        var pipeline = new EffectPipeline([spin]);
        await using var session = new StreamSession(pipeline);

        var startedTcs = new TaskCompletionSource<FrameDimensions>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstPreviewTcs = new TaskCompletionSource<FrameDimensions>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var spinDoneTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        double lastFps = 0.0;
        double currentZoom = 1.0;
        int previewCount = 0;
        bool sawSpinStart = false;
        string? errorMsg = null;

        session.StreamStarted += dims =>
        {
            Console.WriteLine($"Stream active: {dims.Width}x{dims.Height} on {devPath}");
            startedTcs.TrySetResult(dims);
        };
        session.PreviewFrameReady += (_, pDims) =>
        {
            int count = Interlocked.Increment(ref previewCount);
            if (count == 1)
            {
                Console.WriteLine($"First preview frame arrived: {pDims.Width}x{pDims.Height}");
                firstPreviewTcs.TrySetResult(pDims);
            }
        };
        session.LiveFpsChanged += fps =>
        {
            lastFps = fps;
            Console.WriteLine($"Live FPS: {fps:F1}");
        };
        session.ZoomSynced += z =>
        {
            currentZoom = z;
            Console.WriteLine($"Zoom synced: {z:F2}x");
        };
        session.StreamError += msg =>
        {
            errorMsg = msg;
            Console.Error.WriteLine($"Stream error: {msg}");
            startedTcs.TrySetException(new InvalidOperationException(msg));
            firstPreviewTcs.TrySetException(new InvalidOperationException(msg));
        };
        spin.ActiveChanged += active =>
        {
            if (active)
            {
                sawSpinStart = true;
                Console.WriteLine("SpinThatShitEffect started.");
            }
            else if (sawSpinStart)
            {
                Console.WriteLine("SpinThatShitEffect completed cleanly.");
                spinDoneTcs.TrySetResult();
            }
        };

        var config = new StreamConfig(
            Serial: ready.Serial,
            ScrcpyVersion: scrcpyVersion,
            ServerJarPath: string.Empty,
            VirtualDevice: devPath,
            CameraId: "0",
            CameraFacing: "back",
            AspectRatio: "16:9",
            ResolutionPreset: "1080p",
            TargetFps: 0,
            BitrateBps: 10_000_000,
            CaptureOrientation: 0,
            InitialZoom: 1.0,
            ZoomMin: 0.6,
            ZoomMax: 30.0,
            InitialTorch: false
        );

        session.Start(config);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Task.WhenAll(startedTcs.Task, firstPreviewTcs.Task).WaitAsync(timeoutCts.Token);

        Console.WriteLine(
            "Testing live zoom (0.6x), crop, mirror, flip180 + SpinThatShitEffect..."
        );
        session.SetTargetZoom(0.6);
        currentZoom = 0.6;
        session.UpdateLiveTransform(
            new FrameTransform(new CropRect(0.2, 0.2, 0.6, 0.6), Mirror: true, Flip180: true)
        );
        spin.Trigger();

        await spinDoneTcs.Task.WaitAsync(timeoutCts.Token);
        await Task.Delay(500, timeoutCts.Token);

        await session.StopAsync();
        Console.WriteLine(
            $"Live smoke summary: previews={previewCount} lastFps={lastFps:F1} zoom={currentZoom:F2} error={errorMsg ?? "none"}"
        );
        return string.IsNullOrEmpty(errorMsg) && previewCount > 0 && sawSpinStart ? 0 : 1;
    }
}
