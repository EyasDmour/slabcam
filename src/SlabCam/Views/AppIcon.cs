using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace SlabCam.Views;

/// <summary>Loads the application icon from the compiled <c>avares://</c> asset bundle.</summary>
internal static class AppIcon
{
    private static WindowIcon? _cached;

    public static WindowIcon Load()
    {
        if (_cached is not null)
            return _cached;

        using Stream stream = AssetLoader.Open(new Uri("avares://slabcam/Assets/slabcam.png"));
        return _cached = new WindowIcon(new Bitmap(stream));
    }
}
