using System.Diagnostics;
using SlabCam.Platform;

namespace SlabCam.Sinks;

public readonly record struct VirtualDeviceReady(string DevicePath);

public readonly record struct VirtualDeviceError(string Message);

public union VirtualDeviceResult(VirtualDeviceReady, VirtualDeviceError);

public interface IVirtualCameraSetup
{
    string FindVirtualDevice();
    Task<VirtualDeviceResult> EnsureVirtualDeviceAsync(CancellationToken ct = default);
}

public sealed class PlatformVirtualCameraSetup : IVirtualCameraSetup
{
    public string FindVirtualDevice() => VideoSinkFactory.FindAvailableVirtualDevice();

    public async Task<VirtualDeviceResult> EnsureVirtualDeviceAsync(CancellationToken ct = default)
    {
        string existing = FindVirtualDevice();
        if (!string.IsNullOrEmpty(existing))
            return new VirtualDeviceReady(existing);

        if (OperatingSystem.IsWindows())
        {
            if (!WindowsVirtualCamInstaller.IsWindows11OrGreater())
                return new VirtualDeviceError(WindowsVirtualCamInstaller.UnsupportedOsMessage);

            (bool regOk, string? regErr) = await WindowsVirtualCamInstaller
                .RunElevatedSelfAsync("--register-vcam", ct)
                .ConfigureAwait(false);
            if (!regOk)
                return new VirtualDeviceError(
                    regErr ?? "Could not register SlabCam Virtual Camera."
                );

            string registered = FindVirtualDevice();
            if (string.IsNullOrEmpty(registered))
                return new VirtualDeviceError(
                    "SlabCam Virtual Camera registration completed, but the COM server was not detected."
                );

            return new VirtualDeviceReady(registered);
        }

        if (!OperatingSystem.IsLinux())
            return new VirtualDeviceError(
                "Virtual webcam output is only supported on Linux and Windows."
            );

        if (V4l2VideoSink.IsLoopbackModuleLoaded())
        {
            return new VirtualDeviceError(
                "v4l2loopback is loaded without SlabCam or PhoneCamera. Unload it with: sudo modprobe -r v4l2loopback"
            );
        }

        int freeNr = V4l2VideoSink.FindFreeVideoNumber();
        if (freeNr < 0)
            return new VirtualDeviceError("No free /dev/videoN slot available.");

        try
        {
            ProcessStartInfo psi = ToolPaths.CreateStartInfo(
                "pkexec",
                [
                    "modprobe",
                    "v4l2loopback",
                    $"video_nr={freeNr}",
                    "card_label=SlabCam",
                    "exclusive_caps=1",
                ]
            );
            using var proc = Process.Start(psi);
            if (proc is null)
                return new VirtualDeviceError("Failed to invoke pkexec modprobe.");

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0)
            {
                return new VirtualDeviceError(
                    "Could not create SlabCam virtual device (authentication cancelled or v4l2loopback missing)."
                );
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new VirtualDeviceError(ex.Message);
        }

        string created = FindVirtualDevice();
        if (string.IsNullOrEmpty(created))
            return new VirtualDeviceError(
                "v4l2loopback loaded, but SlabCam device did not appear."
            );

        return new VirtualDeviceReady(created);
    }
}
