using Avalonia;
using SlabCam.Cli;
using SlabCam.Services;

namespace SlabCam;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppLog.Info("Program",
            $"Startup pid={Environment.ProcessId} args=[{string.Join(' ', args)}] " +
            $"wayland={Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "<none>"} " +
            $"session={Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "<none>"}");
        AppLog.Info("Program", $"LogFile={AppLog.LogFilePath}");
        if (args.Length > 0)
        {
            string outDir = Path.Combine(Environment.CurrentDirectory, "dist");

            switch (args[0])
            {
                case "--obamify-demo":
                    var obamifyPath = Path.Combine(outDir, "obamify-demo");
                    return ObamifyDemoRunner.Run(obamifyPath);

                case "--spin-demo":
                    var spinPath = Path.Combine(outDir, "spin-demo");
                    return SpinDemoRunner.Run(spinPath);

                case "--live-smoke-test":
                    return LiveSmokeTestRunner.RunAsync().GetAwaiter().GetResult();
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseWaylandWithFallback()
            .WithInterFont()
            .LogToTrace();
}
