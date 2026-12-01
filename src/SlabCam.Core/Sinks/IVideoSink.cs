namespace SlabCam.Core.Sinks;

public interface IVideoSink : IDisposable
{
    bool IsOpen { get; }
    string DevicePath { get; }

    bool Open(string devicePath, int width, int height, double fps, out string? error);
    bool WriteFrame(ReadOnlySpan<byte> yuv420);
    void Close();
}
