using System.Text.Json;
using System.Text.Json.Serialization;
using SlabCam.Models;

namespace SlabCam.Services;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SlabCamSettings))]
internal sealed partial class SlabCamSettingsJsonContext : JsonSerializerContext;

/// <summary>Loads and atomically saves <see cref="SlabCamSettings"/> as JSON in the user config directory.</summary>
public sealed class SlabCamSettingsStore
{
    private readonly string _settingsPath;

    public SlabCamSettingsStore(string? settingsPath = null)
    {
        _settingsPath = settingsPath
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "slabcam",
                "settings.json"
            );
    }

    public SlabCamSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
                return new SlabCamSettings();

            return JsonSerializer
                .Deserialize(
                    File.ReadAllText(_settingsPath),
                    SlabCamSettingsJsonContext.Default.SlabCamSettings
                )
                ?.Normalize()
                ?? new SlabCamSettings();
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SlabCamSettings();
        }
    }

    public bool TrySave(SlabCamSettings settings)
    {
        string? directory = Path.GetDirectoryName(_settingsPath);
        if (string.IsNullOrEmpty(directory))
            return false;

        string temporaryPath = $"{_settingsPath}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(directory);
            string json = JsonSerializer.Serialize(
                settings.Normalize(),
                SlabCamSettingsJsonContext.Default.SlabCamSettings
            );
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, _settingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Best effort: a stale temp file is harmless.
            try
            {
                File.Delete(temporaryPath);
            }
            catch { }

            return false;
        }
    }
}
