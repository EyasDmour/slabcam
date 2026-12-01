using Avalonia;
using SlabCam.App.Cli;

namespace SlabCam.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--spin-demo")
        {
            string outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "slabcam-spin-demo");
            return SpinDemoRunner.Run(outDir);
        }

        if (args.Length > 0 && args[0] == "--obamify-demo")
        {
            string outDir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "slabcam-obamify-demo");
            return ObamifyDemoRunner.Run(outDir);
        }

        if (args.Length > 0 && args[0] == "--live-smoke-test")
            return LiveSmokeTestRunner.RunAsync().GetAwaiter().GetResult();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
