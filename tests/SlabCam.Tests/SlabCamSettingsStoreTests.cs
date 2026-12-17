using SlabCam.Models;
using SlabCam.Services;
using Xunit;

namespace SlabCam.Tests;

public sealed class SlabCamSettingsStoreTests
{
    [Fact]
    public void SettingsAreSavedAndLoadedWithNormalization()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"slabcam-settings-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "settings.json");
        var store = new SlabCamSettingsStore(path);

        try
        {
            var settings = new SlabCamSettings(
                AspectRatio: "1:1",
                ResolutionPreset: "1920x1920",
                TargetFps: 60,
                BitrateMbps: 24,
                VideoCodec: "AV1",
                Decoder: DecoderBackend.Cuda,
                CameraFacing: "front",
                Portrait: true,
                Mirror: true,
                Flip180: true,
                Torch: true,
                Zoom: 2.5,
                Crop: new CropRect(0.1, 0.2, 0.5, 0.6),
                CropLockAspect: false
            );

            Assert.True(store.TrySave(settings));
            Assert.Equal(settings with { VideoCodec = "av1" }, store.Load());
            Assert.Contains("\"Decoder\": \"cuda\"", File.ReadAllText(path));
            Assert.DoesNotContain("IsFullFrame", File.ReadAllText(path));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EffectTuningIsSavedAndLoaded()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"slabcam-settings-{Guid.NewGuid():N}");
        var store = new SlabCamSettingsStore(Path.Combine(directory, "settings.json"));

        try
        {
            var tuning = new Dictionary<string, double>
            {
                ["slap.minTravel"] = 0.6,
                ["vision.rate"] = 8,
            };
            Assert.True(store.TrySave(new SlabCamSettings(EffectTuning: tuning)));
            Assert.Equal(tuning, store.Load().EffectTuning);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingOrInvalidSettingsUseDefaults()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"slabcam-settings-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "settings.json");
        var store = new SlabCamSettingsStore(path);

        try
        {
            Assert.Equal(new SlabCamSettings(), store.Load());
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, "not valid JSON");
            Assert.Equal(new SlabCamSettings(), store.Load());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
