namespace SlabCam.Sinks;

public static class VideoSinkFactory
{
    public static IVideoSink CreatePlatformSink()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsMfVirtualCamSink();
        if (OperatingSystem.IsLinux())
            return new V4l2VideoSink();
        throw new PlatformNotSupportedException(
            "SlabCam virtual webcam output supports Linux (v4l2loopback) and Windows 11 (Media Foundation Virtual Camera)."
        );
    }

    public static string FindAvailableVirtualDevice()
    {
        if (OperatingSystem.IsWindows())
            return
                WindowsVirtualCamInstaller.IsWindows11OrGreater()
                && WindowsVirtualCamInstaller.IsRegistered()
                ? VirtualCamProtocol.FriendlyName
                : string.Empty;
        if (OperatingSystem.IsLinux())
            return V4l2VideoSink.FindVirtualDevice();
        return string.Empty;
    }
}
