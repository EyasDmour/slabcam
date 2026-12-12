using Avalonia;
using SlabCam;
using SlabCam.Sinks;

static AppBuilder BuildAvaloniaApp() =>
    AppBuilder
        .Configure<App>()
        .UsePlatformDetect()
        .UseWaylandWithFallback()
        .WithInterFont()
        .LogToTrace();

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
