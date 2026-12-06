using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SlabCam.Services;

public sealed partial class LocalizationService : ObservableObject, IDisposable
{
    private readonly string _languageFilePath;
    private readonly Dictionary<string, string> _english = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _active = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;

    public LocalizationService(string? languageOverride = null, string? languageFilePath = null)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _languageFilePath = languageFilePath
            ?? Path.Combine(home, ".config", "omarchy", "language");

        LoadCatalog("en", _english);

        string code = !string.IsNullOrWhiteSpace(languageOverride)
            ? languageOverride.Trim()
            : ReadLanguageCode(_languageFilePath);

        ApplyLanguage(code);

        if (string.IsNullOrWhiteSpace(languageOverride))
            ArmWatcher();
    }

    public string LanguageCode { get; private set; } = "en";

    public IReadOnlyDictionary<string, string> EnglishCatalog => _english;

    // Strongly-typed properties for zero-typo compiled XAML bindings.
    public string AppTitle => this["SlabCam"];
    public string Cropped => this["Cropped"];
    public string Spinning => this["Spinning"];
    public string Uw => this["UW"];
    public string Tele => this["Tele"];
    public string LockCropRatio => this["Lock crop ratio"];
    public string ResetCrop => this["Reset Crop"];
    public string DeviceAndCamera => this["Device & Camera"];
    public string NoPhoneDetected => this["No phone detected"];
    public string Refresh => this["Refresh"];
    public string DefaultBack => this["Default (Back)"];
    public string LiveControls => this["Live Controls"];
    public string Instant => this["INSTANT"];
    public string Zoom => this["Zoom"];
    public string Torch => this["Torch"];
    public string Mirror => this["Mirror"];
    public string Flip180 => this["Flip 180°"];
    public string FunEffects => this["Fun Effects"];
    public string SpinThatShit => this["Spin That Shit"];
    public string Obamified => this["Obamified"];
    public string ObamifyTooltip =>
        this["Freeze frame and morph pixels into Obama (adapted from Spu7Nix/obamify, MIT)"];
    public string ObamifyCredit =>
        this["Obamify effect adapted from Spu7Nix/obamify (MIT License)"];
    public string ObamaStrength => this["Obama strength"];
    public string ObamaStrengthTooltip =>
        this["Lower keeps more of your original frame (applies on next Obamify)"];
    public string ChooseTarget => this["Choose…"];
    public string ResetTargetTooltip => this["Reset target back to Obama"];
    public string CropTargetTitle => this["Crop Target Image"];
    public string CropTargetHint =>
        this["Drag to move, drag corners or scroll to resize (1:1 square, 128×128)."];
    public string Reset => this["Reset"];
    public string Cancel => this["Cancel"];
    public string UseTarget => this["Use Target"];
    public string VideoOutput => this["Video Output"];
    public string Orientation => this["Orientation"];
    public string Landscape => this["Landscape"];
    public string Portrait => this["Portrait"];
    public string AspectRatio => this["Aspect Ratio"];
    public string Native => this["Native"];
    public string Resolution => this["Resolution"];
    public string FrameRate => this["Frame Rate"];
    public string Bitrate => this["Bitrate"];
    public string Codec => this["Codec"];
    public string Shortcuts => this["Shortcuts"];

    [IndexerName("Item")]
    public string this[string key] => Translate(key);

    public string Translate(string key) =>
        _active.TryGetValue(key, out string? value) && !string.IsNullOrEmpty(value) ? value : key;

    public string Format(string key, params object[] args)
    {
        string text = Translate(key);
        for (int i = 0; i < args.Length; i++)
            text = text.Replace(
                $"%{i + 1}",
                Convert.ToString(args[i], CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            );
        return text;
    }

    public void SetLanguage(string code)
    {
        if (string.Equals(LanguageCode, code, StringComparison.Ordinal))
            return;
        ApplyLanguage(code);
    }

    public static IReadOnlyDictionary<string, string> LoadEmbeddedCatalog(string code)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        LoadCatalog(code, dict);
        return dict;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private void ApplyLanguage(string rawCode)
    {
        string code = NormalizeLanguageCode(rawCode);
        LanguageCode = code;
        _active.Clear();
        foreach (KeyValuePair<string, string> kv in _english)
            _active[kv.Key] = kv.Value;

        if (!string.Equals(code, "en", StringComparison.OrdinalIgnoreCase))
        {
            int dash = code.IndexOf('-');
            if (dash > 0)
                LoadCatalog(code[..dash], _active);
            LoadCatalog(code, _active);
        }

        OnPropertyChanged(string.Empty);
    }

    private static string ReadLanguageCode(string path)
    {
        string? envLang = Environment.GetEnvironmentVariable("OMARCHY_LANGUAGE");
        if (!string.IsNullOrWhiteSpace(envLang))
            return envLang.Trim();

        try
        {
            if (File.Exists(path))
                return File.ReadAllText(path).Trim();
        }
        catch
        {
            // Fall back to English.
        }
        return "en";
    }

    private static string NormalizeLanguageCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "en";
        return code.Trim().Replace('_', '-');
    }

    private static void LoadCatalog(string code, Dictionary<string, string> target)
    {
        Assembly asm = typeof(LocalizationService).Assembly;
        string suffix = $".Assets.i18n.{code}.json";
        string? resourceName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName is null)
            return;

        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
            return;

        using JsonDocument doc = JsonDocument.Parse(stream);
        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
                target[prop.Name] = prop.Value.GetString() ?? prop.Name;
        }
    }

    private void ArmWatcher()
    {
        string? dir = Path.GetDirectoryName(_languageFilePath);
        string file = Path.GetFileName(_languageFilePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return;

        try
        {
            _watcher = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => ApplyLanguage(ReadLanguageCode(_languageFilePath));
            _watcher.Created += (_, _) => ApplyLanguage(ReadLanguageCode(_languageFilePath));
        }
        catch
        {
            // Ignore watcher issues.
        }
    }
}
