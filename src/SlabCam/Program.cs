using Avalonia;
using SlabCam.Sinks;

namespace SlabCam;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string? error = null;
        bool? ok = args.FirstOrDefault() switch
        {
            "--register-vcam" => WindowsVirtualCamInstaller.InstallAndRegister(out error),
            "--unregister-vcam" => WindowsVirtualCamInstaller.UnregisterAndRemove(out error),
            _ => null,
        };

        if (ok is not null)
        {
            if (ok == false)
                Console.Error.WriteLine(error ?? "Virtual camera setup failed.");
            return ok == true ? 0 : 1;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .UseWaylandWithFallback()
            .WithInterFont()
            .LogToTrace();
}
