namespace SlabCam.Core.Sinks;

public static class VideoSinkFactory
{
    public static IVideoSink CreatePlatformSink()
    {
        if (OperatingSystem.IsWindows())
            return new ObsVirtualCamSink();
        if (OperatingSystem.IsLinux())
            return new V4l2VideoSink();
        throw new PlatformNotSupportedException("SlabCam virtual webcam output supports Linux (v4l2loopback) and Windows (OBS Virtual Camera).");
    }

    public static string FindAvailableVirtualDevice()
    {
        if (OperatingSystem.IsWindows())
            return ObsVirtualCamSink.IsObsVirtualCamRegistered() ? "OBS Virtual Camera" : string.Empty;
        if (OperatingSystem.IsLinux())
            return V4l2VideoSink.FindVirtualDevice();
        return string.Empty;
    }
}
