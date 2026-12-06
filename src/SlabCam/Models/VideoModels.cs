namespace SlabCam.Models;

public readonly record struct FrameDimensions(int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0 && (Width & 1) == 0 && (Height & 1) == 0;
    public int ChromaWidth => Width / 2;
    public int ChromaHeight => Height / 2;
    public int YPlaneLength => Width * Height;
    public int ChromaPlaneLength => ChromaWidth * ChromaHeight;
    public int Yuv420Length => YPlaneLength + (ChromaPlaneLength * 2);
}

public readonly record struct CropRect(double X, double Y, double W, double H)
{
    public const double MinSize = 0.1;

    public static CropRect FullFrame => new(0.0, 0.0, 1.0, 1.0);

    public bool IsFullFrame => X <= 1e-4 && Y <= 1e-4 && W >= 0.9999 && H >= 0.9999;

    public bool IsApproximatelyEqual(CropRect other) =>
        Math.Abs(X - other.X) < 1e-6 &&
        Math.Abs(Y - other.Y) < 1e-6 &&
        Math.Abs(W - other.W) < 1e-6 &&
        Math.Abs(H - other.H) < 1e-6;

    public static CropRect Clamped(double x, double y, double w, double h)
    {
        w = Math.Clamp(w, MinSize, 1.0);
        h = Math.Clamp(h, MinSize, 1.0);
        x = Math.Clamp(x, 0.0, 1.0 - w);
        y = Math.Clamp(y, 0.0, 1.0 - h);
        return new CropRect(x, y, w, h);
    }
}

public readonly record struct FrameTransform(CropRect Crop, bool Mirror = false, bool Flip180 = false)
{
    public static FrameTransform Identity => new(CropRect.FullFrame);

    public bool IsIdentity => Crop.IsFullFrame && !Mirror && !Flip180;
}

public sealed record DeviceInfo(
    string Serial,
    string State,
    string Model,
    bool IsWireless,
    string Label);

public sealed record CameraInfo(
    string Id,
    string Facing,
    string MaxResolution,
    double ZoomMin,
    double ZoomMax,
    string Label);

public sealed record StreamConfig(
    string Serial,
    string ScrcpyVersion,
    string ServerJarPath,
    string VirtualDevice,
    string CameraId,
    string CameraFacing,
    string AspectRatio,
    string ResolutionPreset,
    int TargetFps,
    int BitrateBps,
    int CaptureOrientation,
    double InitialZoom,
    double ZoomMin,
    double ZoomMax,
    bool InitialTorch,
    string VideoCodec = "h264");

public static class VideoPresets
{
    public static string NormalizeVideoCodec(string? codec) => codec?.Trim().ToLowerInvariant() switch
    {
        "h265" or "hevc" => "h265",
        "av1" => "av1",
        _ => "h264",
    };

    public static uint ScrcpyCodecId(string? codec) => NormalizeVideoCodec(codec) switch
    {
        "h265" => 0x68323635u, // "h265"
        "av1" => 0x00617631u,  // "\0av1"
        _ => 0x68323634u,      // "h264"
    };

    public static string FfmpegInputFormat(string? codec) => NormalizeVideoCodec(codec) switch
    {
        "h265" => "hevc",
        "av1" => "ivf",
        _ => "h264",
    };

    public static bool UsesIvfMuxing(string? codec) => NormalizeVideoCodec(codec) == "av1";

    public static int AutoBitrateMbps(string preset) => preset switch
    {
        "480p" => 4,
        "720p" => 8,
        "1080p" => 16,
        "1440p" => 24,
        "4k" => 32,
        _ => 40,
    };

    public static int PresetMaxSize(string preset, string aspectRatio) => (preset, aspectRatio) switch
    {
        ("480p", "16:9") => 854,
        ("480p", "1:1") => 480,
        ("480p", _) => 640,
        ("720p", "16:9") => 1280,
        ("720p", "1:1") => 720,
        ("720p", _) => 960,
        ("1080p", "16:9") => 1920,
        ("1080p", "1:1") => 1080,
        ("1080p", _) => 1440,
        ("1440p", "16:9") => 2560,
        ("1440p", "1:1") => 1440,
        ("1440p", _) => 1920,
        ("4k", "16:9") => 3840,
        ("4k", "1:1") => 2160,
        ("4k", _) => 2880,
        _ => 0,
    };
}
