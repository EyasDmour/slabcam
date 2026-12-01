using System.Diagnostics;
using SlabCam.Core.Platform;

namespace SlabCam.Core.Sinks;

public interface IVirtualCameraSetup
{
    string FindVirtualDevice();
    Task<(bool Success, string DevicePath, string? Error)> EnsureVirtualDeviceAsync(CancellationToken ct = default);
}

public sealed class PlatformVirtualCameraSetup : IVirtualCameraSetup
{
    public string FindVirtualDevice() => VideoSinkFactory.FindAvailableVirtualDevice();

    public async Task<(bool Success, string DevicePath, string? Error)> EnsureVirtualDeviceAsync(CancellationToken ct = default)
    {
        string existing = FindVirtualDevice();
        if (!string.IsNullOrEmpty(existing))
            return (true, existing, null);

        if (OperatingSystem.IsWindows())
        {
            return (false, string.Empty,
                "OBS Virtual Camera not found. Install OBS Studio (26+) once to register it (OBS does not need to stay open).");
        }

        if (!OperatingSystem.IsLinux())
            return (false, string.Empty, "Virtual webcam output is only supported on Linux and Windows.");

        if (V4l2VideoSink.IsLoopbackModuleLoaded())
        {
            return (false, string.Empty,
                "v4l2loopback is loaded without SlabCam or PhoneCamera. Unload it with: sudo modprobe -r v4l2loopback");
        }

        int freeNr = V4l2VideoSink.FindFreeVideoNumber();
        if (freeNr < 0)
            return (false, string.Empty, "No free /dev/videoN slot available.");

        try
        {
            ProcessStartInfo psi = ToolPaths.CreateStartInfo(
                "pkexec",
                [
                    "modprobe", "v4l2loopback",
                    $"video_nr={freeNr}",
                    "card_label=SlabCam",
                    "exclusive_caps=1",
                ]);
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, string.Empty, "Failed to invoke pkexec modprobe.");

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                return (false, string.Empty,
                    "Could not create SlabCam virtual device (authentication cancelled or v4l2loopback missing).");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }

        string created = FindVirtualDevice();
        if (string.IsNullOrEmpty(created))
            return (false, string.Empty, "v4l2loopback loaded, but SlabCam device did not appear.");

        return (true, created, null);
    }
}
