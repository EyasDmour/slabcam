using Avalonia.Controls;
using Avalonia.Platform;

namespace SlabCam.Views;

/// <summary>Loads the application icon from the compiled <c>avares://</c> asset bundle.</summary>
internal static class AppIcon
{
    private static WindowIcon? _cached;

    // Windows picks its title bar and taskbar sizes out of the .ico, whose small frames are
    // drawn for those sizes; shrinking the large PNG would blur the pixel art.
    public static WindowIcon Load()
    {
        if (_cached is not null)
            return _cached;

        string file = OperatingSystem.IsWindows() ? "slabcam.ico" : "slabcam.png";
        using Stream stream = AssetLoader.Open(new Uri($"avares://slabcam/Assets/{file}"));
        return _cached = new WindowIcon(stream);
    }
}
