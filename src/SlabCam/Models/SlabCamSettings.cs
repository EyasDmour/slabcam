namespace SlabCam.Models;

/// <summary>User choices restored at startup and saved on a clean exit.</summary>
public sealed record SlabCamSettings(
    string AspectRatio = "16:9",
    string ResolutionPreset = "1080p",
    int TargetFps = 0,
    int BitrateMbps = 0,
    string VideoCodec = "h265",
    DecoderBackend Decoder = DecoderBackend.Auto,
    string CameraFacing = "back",
    bool Portrait = false,
    bool Mirror = false,
    bool Flip180 = false,
    bool Torch = false,
    double Zoom = 1.0,
    CropRect? Crop = null,
    bool CropLockAspect = true,
    Dictionary<string, double>? EffectTuning = null,
    bool ComputerVision = false,
    bool HidePreview = false
)
{
    /// <summary>Replaces out-of-range values from a hand-edited or older settings file.</summary>
    public SlabCamSettings Normalize() =>
        this with
        {
            AspectRatio = AspectRatio is "native" or "16:9" or "1:1" ? AspectRatio : "16:9",
            ResolutionPreset = string.IsNullOrWhiteSpace(ResolutionPreset)
                ? "1080p"
                : ResolutionPreset.Trim(),
            TargetFps = Math.Clamp(TargetFps, 0, 1000),
            BitrateMbps = Math.Clamp(BitrateMbps, 0, 40),
            VideoCodec = VideoPresets.NormalizeVideoCodec(VideoCodec),
            Decoder = Enum.IsDefined(Decoder) ? Decoder : DecoderBackend.Auto,
            CameraFacing = CameraFacing is "front" or "back" or "external" ? CameraFacing : "back",
            Zoom = Math.Clamp(Zoom, 0.1, 100.0),
            Crop = Crop is { } c ? CropRect.Clamped(c.X, c.Y, c.W, c.H) : null,
        };
}
