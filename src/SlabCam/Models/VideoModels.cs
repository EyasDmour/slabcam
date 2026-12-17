using System.Globalization;
using System.Text.Json.Serialization;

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

    [JsonIgnore]
    public bool IsFullFrame => X <= 1e-4 && Y <= 1e-4 && W >= 0.9999 && H >= 0.9999;

    public bool IsApproximatelyEqual(CropRect other) =>
        Math.Abs(X - other.X) < 1e-6
        && Math.Abs(Y - other.Y) < 1e-6
        && Math.Abs(W - other.W) < 1e-6
        && Math.Abs(H - other.H) < 1e-6;

    public static CropRect Clamped(double x, double y, double w, double h)
    {
        w = Math.Clamp(w, MinSize, 1.0);
        h = Math.Clamp(h, MinSize, 1.0);
        x = Math.Clamp(x, 0.0, 1.0 - w);
        y = Math.Clamp(y, 0.0, 1.0 - h);
        return new CropRect(x, y, w, h);
    }
}

public readonly record struct FrameTransform(
    CropRect Crop,
    bool Mirror = false,
    bool Flip180 = false
)
{
    public static FrameTransform Identity => new(CropRect.FullFrame);

    public bool IsIdentity => Crop.IsFullFrame && !Mirror && !Flip180;
}

public sealed record DeviceInfo(
    string Serial,
    string State,
    string Model,
    bool IsWireless,
    string Label
);

/// <summary>A service a phone advertises on the local network for wireless debugging.</summary>
public sealed record MdnsService(string Name, string Type, string Address)
{
    /// <summary>Advertised while the phone's pairing screen is open.</summary>
    public const string PairingType = "_adb-tls-pairing._tcp";
}

public sealed record HighSpeedCameraMode(FrameDimensions Size, IReadOnlyList<int> FpsValues);

public enum StreamPriority
{
    Balanced,
    FrameRate,
    Quality,
    Manual,
}

public sealed record CameraInfo(
    string Id,
    string Facing,
    string MaxResolution,
    double ZoomMin,
    double ZoomMax,
    string Label,
    IReadOnlyList<FrameDimensions>? SupportedSizes = null,
    IReadOnlyList<HighSpeedCameraMode>? HighSpeedModes = null,
    IReadOnlyList<int>? SupportedFps = null
);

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
    string CaptureOrientation,
    double InitialZoom,
    double ZoomMin,
    double ZoomMax,
    bool InitialTorch,
    string VideoCodec = "h265",
    string? VideoCodecOptions = null,
    DecoderBackend Decoder = DecoderBackend.Auto
);

public static class VideoPresets
{
    public static string NormalizeVideoCodec(string? codec) =>
        codec?.Trim().ToLowerInvariant() switch
        {
            "h265" or "hevc" => "h265",
            "av1" => "av1",
            _ => "h264",
        };

    public static uint ScrcpyCodecId(string? codec) =>
        NormalizeVideoCodec(codec) switch
        {
            "h265" => 0x68323635u, // "h265"
            "av1" => 0x00617631u, // "\0av1"
            _ => 0x68323634u, // "h264"
        };

    /// <summary>
    /// Computes scrcpy's <c>capture_orientation</c> value for Portrait, Flip 180°, and Mirror.
    /// scrcpy's <c>flip&lt;deg&gt;</c> flips horizontally before rotating clockwise, so rotating by
    /// <c>deg</c> then mirroring horizontally equals <c>flip((360 - deg) % 360)</c>.
    /// </summary>
    public static string BuildCaptureOrientation(
        bool portrait,
        string cameraFacing,
        bool mirror,
        bool flip180
    )
    {
        int baseOrient = portrait ? (cameraFacing == "front" ? 270 : 90) : 0;
        int rot = (baseOrient + (flip180 ? 180 : 0)) % 360;
        if (!mirror)
        {
            return rot switch
            {
                90 => "90",
                180 => "180",
                270 => "270",
                _ => string.Empty,
            };
        }

        return ((360 - rot) % 360) switch
        {
            90 => "flip90",
            180 => "flip180",
            270 => "flip270",
            _ => "flip0",
        };
    }

    public static bool TryParseExactSize(string? value, out FrameDimensions dims)
    {
        dims = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        ReadOnlySpan<char> span = value.AsSpan().Trim();
        int sep = span.IndexOfAny('x', 'X', '×');
        if (sep <= 0 || sep >= span.Length - 1)
            return false;

        if (!int.TryParse(span[..sep], out int w) || !int.TryParse(span[(sep + 1)..], out int h))
            return false;

        var parsed = new FrameDimensions(w, h);
        if (!parsed.IsValid)
            return false;

        dims = parsed;
        return true;
    }

    public static string FormatExactSizeKey(FrameDimensions dims) => $"{dims.Width}x{dims.Height}";

    public static string FormatExactSizeLabel(FrameDimensions dims) =>
        $"{dims.Width}×{dims.Height}";

    public static int AutoBitrateMbps(string preset)
    {
        switch (preset)
        {
            case "480p":
                return 4;
            case "720p":
                return 8;
            case "1080p":
                return 16;
            case "1440p":
                return 24;
            case "4k":
                return 32;
            case "max":
                return 40;
        }

        if (TryParseExactSize(preset, out FrameDimensions dims))
        {
            long pixels = (long)dims.Width * dims.Height;
            if (pixels <= 400_000)
                return 4;
            if (pixels <= 1_100_000)
                return 8;
            if (pixels <= 2_500_000)
                return 16;
            if (pixels <= 4_500_000)
                return 24;
            if (pixels <= 9_500_000)
                return 32;
            return 40;
        }

        return 40;
    }

    public static StreamPriority ResolvePriority(int targetFps, int bitrateMbps) =>
        (targetFps > 0, bitrateMbps > 0) switch
        {
            (true, false) => StreamPriority.FrameRate,
            (false, true) => StreamPriority.Quality,
            (true, true) => StreamPriority.Manual,
            _ => StreamPriority.Balanced,
        };

    public static int ResolveBitrateMbps(
        string resolutionKey,
        int targetFps,
        int bitrateMbps,
        bool isWireless
    )
    {
        if (bitrateMbps > 0)
            return bitrateMbps;

        int baseMbps = AutoBitrateMbps(resolutionKey);
        if (targetFps <= 0)
            return baseMbps;

        // Frame-rate priority: keep bitrate lean so the encoder or link does not throttle frames.
        return Math.Clamp(baseMbps, 4, isWireless ? 8 : 16);
    }

    public static string? BuildVideoCodecOptions(int targetFps) =>
        targetFps > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"frame-rate:int={targetFps},operating-rate:int={targetFps},priority:int=0"
            )
            : null;

    public static IReadOnlyList<int> GetSupportedFpsOptions(CameraInfo? camera)
    {
        if (
            camera is null
            || (
                camera.SupportedFps is not { Count: > 0 }
                && camera.HighSpeedModes is not { Count: > 0 }
            )
        )
        {
            return [30, 60, 120];
        }

        HashSet<int> fpsSet = [];
        if (camera.SupportedFps is not null)
        {
            foreach (int fps in camera.SupportedFps)
            {
                if (fps >= 15)
                    fpsSet.Add(fps);
            }
        }

        if (camera.HighSpeedModes is not null)
        {
            foreach (HighSpeedCameraMode mode in camera.HighSpeedModes)
            {
                foreach (int fps in mode.FpsValues)
                {
                    if (fps >= 15)
                        fpsSet.Add(fps);
                }
            }
        }

        if (fpsSet.Count == 0)
            return [30, 60, 120];

        int[] sorted = [.. fpsSet];
        Array.Sort(sorted);
        return sorted;
    }

    public static IReadOnlyList<FrameDimensions> FilterSizesForAspectAndFps(
        CameraInfo? camera,
        string aspectRatio,
        int targetFps
    )
    {
        if (camera is null)
            return [];

        double sensorRatio = TryParseExactSize(camera.MaxResolution, out FrameDimensions maxDims)
            ? (double)maxDims.Width / maxDims.Height
            : 4.0 / 3.0;

        static bool MatchesAspect(FrameDimensions s, string ar, double sensorAr)
        {
            double r = (double)s.Width / s.Height;
            double target = ar switch
            {
                "16:9" => 16.0 / 9.0,
                "1:1" => 1.0,
                _ => sensorAr,
            };
            return Math.Abs(r - target) / target <= 0.08;
        }

        if (targetFps > 60 && camera.HighSpeedModes is { Count: > 0 })
        {
            List<FrameDimensions> hsSizes = camera
                .HighSpeedModes.Where(m => m.FpsValues.Contains(targetFps))
                .Select(m => m.Size)
                .Distinct()
                .OrderByDescending(s => (long)s.Width * s.Height)
                .ThenByDescending(s => s.Width)
                .ToList();

            if (hsSizes.Count > 0)
            {
                List<FrameDimensions> hsMatched = hsSizes
                    .Where(s => MatchesAspect(s, aspectRatio, sensorRatio))
                    .ToList();
                return hsMatched.Count > 0 ? hsMatched : hsSizes;
            }
        }

        if (camera.SupportedSizes is not { Count: > 0 })
            return [];

        List<FrameDimensions> usable = camera
            .SupportedSizes.Where(s => s.Width >= 640 && s.Height >= 360)
            .ToList();
        if (usable.Count == 0)
            usable = [.. camera.SupportedSizes];

        return usable
            .Where(s => MatchesAspect(s, aspectRatio, sensorRatio))
            .Distinct()
            .OrderByDescending(s => (long)s.Width * s.Height)
            .ThenByDescending(s => s.Width)
            .ToList();
    }

    public static string SelectBestResolutionKey(
        IReadOnlyList<string> availableKeys,
        string currentKey
    )
    {
        if (availableKeys.Count == 0)
            return currentKey;

        if (availableKeys.Contains(currentKey, StringComparer.Ordinal))
            return currentKey;

        if (currentKey == "max")
            return availableKeys[0];

        int targetShortEdge;
        if (TryParseExactSize(currentKey, out FrameDimensions curDims))
        {
            targetShortEdge = Math.Min(curDims.Width, curDims.Height);
        }
        else
        {
            targetShortEdge = currentKey switch
            {
                "480p" => 480,
                "720p" => 720,
                "1080p" => 1080,
                "1440p" => 1440,
                "4k" => 2160,
                _ => 1080,
            };
        }

        int targetLongEdge = targetShortEdge * 16 / 9;
        string? bestExactKey = null;
        int bestShortDiff = int.MaxValue;
        int bestLongDiff = int.MaxValue;
        long bestPixels = long.MaxValue;

        foreach (string key in availableKeys)
        {
            if (!TryParseExactSize(key, out FrameDimensions d))
                continue;

            int shortEdge = Math.Min(d.Width, d.Height);
            int longEdge = Math.Max(d.Width, d.Height);
            int shortDiff = Math.Abs(shortEdge - targetShortEdge);
            int longDiff = Math.Abs(longEdge - targetLongEdge);
            long pixels = (long)d.Width * d.Height;

            if (
                shortDiff < bestShortDiff
                || (
                    shortDiff == bestShortDiff
                    && (
                        longDiff < bestLongDiff || (longDiff == bestLongDiff && pixels < bestPixels)
                    )
                )
            )
            {
                bestExactKey = key;
                bestShortDiff = shortDiff;
                bestLongDiff = longDiff;
                bestPixels = pixels;
            }
        }

        if (bestExactKey is not null)
            return bestExactKey;

        return availableKeys.Contains("1080p", StringComparer.Ordinal) ? "1080p" : availableKeys[0];
    }

    public static int PresetMaxSize(string preset, string aspectRatio) =>
        (preset, aspectRatio) switch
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
