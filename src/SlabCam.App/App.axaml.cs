using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SlabCam.App.Services;
using SlabCam.App.ViewModels;
using SlabCam.App.Views;
using SlabCam.Core.Discovery;
using SlabCam.Core.Effects;
using SlabCam.Core.Sinks;
using SlabCam.Effects;

namespace SlabCam.App;

public sealed partial class App : Application
{
    private IHost? _host;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        bool autoProbe = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMARCHY_LOOK_SCREENSHOT"));

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Services.AddSingleton(_ => new OmarchyThemeService());
        builder.Services.AddSingleton(_ => new LocalizationService());
        builder.Services.AddSingleton<IAdbDiscoveryService, AdbDiscoveryService>();
        builder.Services.AddSingleton<IVirtualCameraSetup, PlatformVirtualCameraSetup>();
        builder.Services.AddSingleton<ObamifyEffect>();
        builder.Services.AddSingleton<SpinThatShitEffect>();
        builder.Services.AddSingleton<EffectPipeline>(sp => new EffectPipeline(
        [
            sp.GetRequiredService<ObamifyEffect>(),
            sp.GetRequiredService<SpinThatShitEffect>(),
        ]));
        builder.Services.AddSingleton(sp => new MainWindowViewModel(
            sp.GetRequiredService<IAdbDiscoveryService>(),
            sp.GetRequiredService<IVirtualCameraSetup>(),
            sp.GetRequiredService<EffectPipeline>(),
            sp.GetRequiredService<SpinThatShitEffect>(),
            sp.GetRequiredService<ObamifyEffect>(),
            sp.GetRequiredService<LocalizationService>(),
            sink: null,
            dispatchToUi: action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            },
            autoProbe: autoProbe));

        _host = builder.Build();
        _host.Start();

        OmarchyThemeService themeService = _host.Services.GetRequiredService<OmarchyThemeService>();
        themeService.Start();
        OmarchyThemeService.ApplyToApplication(this, themeService.Current);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainWindowViewModel vm = _host.Services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = vm };
            desktop.MainWindow = window;
            desktop.Exit += (_, _) =>
            {
                vm.Dispose();
                themeService.Dispose();
                _host.Services.GetRequiredService<LocalizationService>().Dispose();
                _host.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                _host.Dispose();
            };

            string? lookShot = Environment.GetEnvironmentVariable("OMARCHY_LOOK_SCREENSHOT");
            if (!string.IsNullOrWhiteSpace(lookShot))
                _ = CaptureLookScreenshotAsync(window, lookShot, desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task CaptureLookScreenshotAsync(
        MainWindow window,
        string shotPath,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        string? rawSize = Environment.GetEnvironmentVariable("OMARCHY_LOOK_SIZE");
        if (!string.IsNullOrWhiteSpace(rawSize))
        {
            string[] parts = rawSize.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
            {
                window.Width = w;
                window.Height = h;
            }
        }

        string rawKeys = Environment.GetEnvironmentVariable("OMARCHY_LOOK_KEYS") ?? string.Empty;
        string[] keys = rawKeys.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        await Task.Delay(700);
        foreach (string key in keys)
        {
            window.TriggerShortcutByToken(key);
            await Task.Delay(250);
        }

        int delayMs = int.TryParse(Environment.GetEnvironmentVariable("OMARCHY_LOOK_DELAY_MS"), out int parsedDelay)
            ? parsedDelay
            : 500;
        await Task.Delay(delayMs);

        string? parent = Path.GetDirectoryName(Path.GetFullPath(shotPath));
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        window.SaveScreenshot(shotPath);
        desktop.Shutdown();
    }
}
