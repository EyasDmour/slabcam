using Avalonia;
using SlabCam.Sinks;

namespace SlabCam;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "--register-vcam":
                    if (WindowsVirtualCamInstaller.InstallAndRegister(out string? regErr))
                        return 0;
                    Console.Error.WriteLine(regErr ?? "Failed to register SlabCam Virtual Camera.");
                    return 1;

                case "--unregister-vcam":
                    if (WindowsVirtualCamInstaller.UnregisterAndRemove(out string? unregErr))
                        return 0;
                    Console.Error.WriteLine(
                        unregErr ?? "Failed to unregister SlabCam Virtual Camera."
                    );
                    return 1;
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .UseWaylandWithFallback()
            .WithInterFont()
            .LogToTrace();
}
