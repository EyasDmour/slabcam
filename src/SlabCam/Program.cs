using Avalonia;
using SlabCam.Cli;
using SlabCam.Services;
using SlabCam.Sinks;

namespace SlabCam;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        DiagLog.Initialize("app");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            DiagLog.Error(
                "AppDomain",
                $"UnhandledException isTerminating={e.IsTerminating}",
                e.ExceptionObject as Exception
            );
        TaskScheduler.UnobservedTaskException += (_, e) =>
            DiagLog.Error("TaskScheduler", "UnobservedTaskException", e.Exception);

        DiagLog.Info("Program", $"Main args=[{string.Join(", ", args)}]");
        AppLog.Info(
            "Program",
            $"Startup pid={Environment.ProcessId} args=[{string.Join(' ', args)}] "
                + $"wayland={Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "<none>"} "
                + $"session={Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "<none>"}"
        );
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

                case "--collect-logs":
                    if (
                        WindowsDiagnosticsCollector.Collect(
                            out string zipPath,
                            out string? collectErr
                        )
                    )
                    {
                        Console.WriteLine($"Saved SlabCam diagnostics to: {zipPath}");
                        return 0;
                    }
                    Console.Error.WriteLine(collectErr ?? "Failed to collect SlabCam diagnostics.");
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
