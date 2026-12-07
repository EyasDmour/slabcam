namespace SlabCam.Sinks;

public readonly record struct SinkOpened;

public readonly record struct SinkOpenError(string Message);

public union SinkOpenResult(SinkOpened, SinkOpenError);

public interface IVideoSink : IDisposable
{
    bool IsOpen { get; }
    string DevicePath { get; }

    SinkOpenResult Open(string devicePath, int width, int height, double fps);
    bool WriteFrame(ReadOnlySpan<byte> yuv420);
    void Close();
}
