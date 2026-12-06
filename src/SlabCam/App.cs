using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SlabCam.Discovery;
using SlabCam.Effects;
using SlabCam.Services;
using SlabCam.Sinks;
using SlabCam.ViewModels;
using SlabCam.Views;

namespace SlabCam;

public sealed class App : Application
{
    private IHost? _host;

    public override void Initialize()
    {
        DefineThemeResources();
        DefineControlStyles();
    }

    /// <summary>
    /// Default palette. <see cref="OmarchyThemeService.ApplyToApplication"/> overwrites these
    /// keys whenever the desktop theme changes, which is why every consumer below binds to the
    /// resource key rather than to a fixed brush.
    /// </summary>
    private void DefineThemeResources()
    {
        Color accent = Color.Parse("#FFD60A");

        Resources["ThemeAccentColor"] = accent;
        Resources["ThemeAccentBrush"] = new SolidColorBrush(accent);
        Resources["ThemeAccentForegroundBrush"] = new SolidColorBrush(Color.Parse("#000000"));
        Resources["ThemeBackgroundBrush"] = new SolidColorBrush(Color.Parse("#0e0e10"));
        Resources["ThemeSurfaceBrush"] = new SolidColorBrush(Color.Parse("#141418"));
        Resources["ThemeForegroundBrush"] = new SolidColorBrush(Color.Parse("#e6e6e9"));
        Resources["ThemeMutedBrush"] = new SolidColorBrush(Color.Parse("#8f8fa0"));
        Resources["ThemeSelectionBrush"] = new SolidColorBrush(Color.Parse("#3a3a40"));
        Resources["ThemeRedBrush"] = new SolidColorBrush(Color.Parse("#f7768e"));
        Resources["ThemeGreenBrush"] = new SolidColorBrush(Color.Parse("#9ece6a"));
        Resources["ThemeCornerRadius"] = new CornerRadius(4);
        Resources["ThemeBadgeCornerRadius"] = new CornerRadius(4);
    }

    private void DefineControlStyles()
    {
        Styles.Add(new FluentTheme());

        // Shared look for every flat "slab" button.
        Styles.Add(
            new Style(x => x.OfType<Button>().Class("slab"))
            {
                Setters =
                {
                    new Setter(
                        TemplatedControl.CornerRadiusProperty,
                        new DynamicResourceExtension("ThemeCornerRadius")
                    ),
                    new Setter(
                        TemplatedControl.ForegroundProperty,
                        new DynamicResourceExtension("ThemeForegroundBrush")
                    ),
                    new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 7)),
                    new Setter(
                        ContentControl.HorizontalContentAlignmentProperty,
                        HorizontalAlignment.Center
                    ),
                    new Setter(
                        ContentControl.VerticalContentAlignmentProperty,
                        VerticalAlignment.Center
                    ),
                },
            }
        );

        // Accent-filled variants. "primary" is the main action, "active" marks a toggled state.
        // Both need the ContentPresenter inside the Fluent button template restyled explicitly,
        // otherwise the theme's own presenter background wins.
        foreach (string variant in new[] { "primary", "active" })
        {
            foreach (
                Style style in AccentVariantStyles(variant, includePressed: variant == "primary")
            )
                Styles.Add(style);
        }

        Styles.Add(
            new Style(x => x.OfType<ComboBox>().Class("slab"))
            {
                Setters =
                {
                    new Setter(
                        TemplatedControl.CornerRadiusProperty,
                        new DynamicResourceExtension("ThemeCornerRadius")
                    ),
                    new Setter(Layoutable.HorizontalAlignmentProperty, HorizontalAlignment.Stretch),
                },
            }
        );
    }

    /// <summary>
    /// The styles that make up one accent variant, in application order. Later styles win on a
    /// tie, so the pressed state must come after the hover state.
    /// </summary>
    private static IEnumerable<Style> AccentVariantStyles(string variant, bool includePressed)
    {
        yield return new Style(x => x.OfType<Button>().Class("slab").Class(variant))
        {
            Setters =
            {
                new Setter(
                    TemplatedControl.BackgroundProperty,
                    new DynamicResourceExtension("ThemeAccentBrush")
                ),
                new Setter(
                    TemplatedControl.ForegroundProperty,
                    new DynamicResourceExtension("ThemeAccentForegroundBrush")
                ),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
            },
        };

        yield return new Style(x => Presenter(variant, x))
        {
            Setters =
            {
                new Setter(
                    TemplatedControl.BackgroundProperty,
                    new DynamicResourceExtension("ThemeAccentBrush")
                ),
                new Setter(
                    TemplatedControl.ForegroundProperty,
                    new DynamicResourceExtension("ThemeAccentForegroundBrush")
                ),
            },
        };

        // XAML wrote hover/press as :pointerover/:pressed on the presenter, but Avalonia 12 keeps
        // pseudo-class selectors non-public. IsPointerOver/IsPressed on the Button itself is the
        // equivalent — opacity is painted over the whole button either way.
        yield return new Style(x =>
            x.OfType<Button>()
                .Class("slab")
                .Class(variant)
                .PropertyEquals(InputElement.IsPointerOverProperty, true)
        )
        {
            Setters = { new Setter(TemplatedControl.OpacityProperty, 0.92) },
        };

        if (!includePressed)
            yield break;

        yield return new Style(x =>
            x.OfType<Button>()
                .Class("slab")
                .Class(variant)
                .PropertyEquals(Button.IsPressedProperty, true)
        )
        {
            Setters = { new Setter(TemplatedControl.OpacityProperty, 0.82) },
        };
    }

    /// <summary>Selector for the ContentPresenter that actually paints a slab button.</summary>
    private static Selector Presenter(string variant, Selector? x) =>
        x!
            .OfType<Button>()
            .Class("slab")
            .Class(variant)
            .Template()
            .OfType<ContentPresenter>()
            .Name("PART_ContentPresenter");

    public override void OnFrameworkInitializationCompleted()
    {
        bool autoProbe = string.IsNullOrEmpty(
            Environment.GetEnvironmentVariable("OMARCHY_LOOK_SCREENSHOT")
        );

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory }
        );

        builder.Services.AddSingleton(_ => new OmarchyThemeService());
        builder.Services.AddSingleton(_ => new LocalizationService());
        builder.Services.AddSingleton<IAdbDiscoveryService, AdbDiscoveryService>();
        builder.Services.AddSingleton<IVirtualCameraSetup, PlatformVirtualCameraSetup>();
        builder.Services.AddSingleton<ObamifyEffect>();
        builder.Services.AddSingleton<SpinThatShitEffect>();
        builder.Services.AddSingleton<EffectPipeline>(sp => new EffectPipeline([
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
            autoProbe: autoProbe
        ));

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
                DiagLog.Info("App", "desktop.Exit shutting down virtual camera & host...");
                if (OperatingSystem.IsWindows())
                    WindowsMfVirtualCamSink.ShutdownVirtualCamera();
                _host.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                _host.Dispose();
                DiagLog.Info("App", "desktop.Exit complete.");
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
        IClassicDesktopStyleApplicationLifetime desktop
    )
    {
        string? rawSize = Environment.GetEnvironmentVariable("OMARCHY_LOOK_SIZE");
        if (!string.IsNullOrWhiteSpace(rawSize))
        {
            string[] parts = rawSize.Split('x');
            if (
                parts.Length == 2
                && int.TryParse(parts[0], out int w)
                && int.TryParse(parts[1], out int h)
            )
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

        int delayMs = int.TryParse(
            Environment.GetEnvironmentVariable("OMARCHY_LOOK_DELAY_MS"),
            out int parsedDelay
        )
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
