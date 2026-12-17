using System.Runtime.InteropServices;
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
using SlabCam.Models;
using SlabCam.Services;
using SlabCam.Sinks;
using SlabCam.ViewModels;
using SlabCam.Views;
using SlabCam.Vision;

namespace SlabCam;

public sealed class App : Application
{
    private IHost? _host;
    private PosixSignalRegistration[] _signals = [];

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        DefineThemeResources();
        DefineControlStyles();
    }

    // One accent for SlabCam's own controls and Fluent's sliders, switches and checkboxes alike.
    private static readonly Color Accent = Color.Parse("#7C9CFF");

    private void DefineThemeResources()
    {
        Resources["ThemeAccentColor"] = Accent;
        Resources["ThemeAccentBrush"] = new SolidColorBrush(Accent);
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
        Styles.Add(
            new FluentTheme
            {
                Palettes = { [ThemeVariant.Dark] = new ColorPaletteResources { Accent = Accent } },
            }
        );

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
            Setters = { new Setter(Visual.OpacityProperty, 0.92) },
        };

        // The accent fill hides Fluent's own disabled look, so a button that can't act is dimmed.
        yield return new Style(x =>
            x.OfType<Button>()
                .Class("slab")
                .Class(variant)
                .PropertyEquals(InputElement.IsEffectivelyEnabledProperty, false)
        )
        {
            Setters = { new Setter(Visual.OpacityProperty, 0.45) },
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
            Setters = { new Setter(Visual.OpacityProperty, 0.82) },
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
        var settingsStore = new SlabCamSettingsStore();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory }
        );

        builder.Services.AddSingleton(new Labels());
        builder.Services.AddSingleton<IAdbDiscoveryService, AdbDiscoveryService>();
        builder.Services.AddSingleton<IVirtualCameraSetup, PlatformVirtualCameraSetup>();
        builder.Services.AddSingleton<ObamifyEffect>();
        builder.Services.AddSingleton<SpinThatShitEffect>();
        builder.Services.AddSingleton<VisionTracker>();
        builder.Services.AddSingleton(sp =>
            VisionEffects.Create(sp.GetRequiredService<VisionTracker>())
        );
        builder.Services.AddSingleton(sp =>
        {
            VisionEffects vision = sp.GetRequiredService<VisionEffects>();
            // Drawing effects come before Face Follow so they move with the crop.
            return new EffectPipeline(
                [
                    vision.DealWithIt,
                    vision.BigHead,
                    vision.FaceFollow,
                    sp.GetRequiredService<ObamifyEffect>(),
                    sp.GetRequiredService<SpinThatShitEffect>(),
                ],
                [vision.Slap],
                sp.GetRequiredService<VisionTracker>(),
                [vision.Tracking]
            );
        });
        builder.Services.AddSingleton(sp => new MainWindowViewModel(
            sp.GetRequiredService<IAdbDiscoveryService>(),
            sp.GetRequiredService<IVirtualCameraSetup>(),
            sp.GetRequiredService<EffectPipeline>(),
            sp.GetRequiredService<SpinThatShitEffect>(),
            sp.GetRequiredService<ObamifyEffect>(),
            sp.GetRequiredService<Labels>(),
            sink: null,
            visionEffects: sp.GetRequiredService<VisionEffects>(),
            dispatchToUi: action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            },
            autoProbe: true,
            initialSettings: settingsStore.Load()
        ));

        // The host is only a service container: starting it would install the console lifetime,
        // which swallows SIGTERM and leaves the window running.
        _host = builder.Build();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainWindowViewModel vm = _host.Services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = vm };
            desktop.MainWindow = window;

            // Close through the normal exit path so settings are saved and the phone's
            // scrcpy server and the virtual camera are released.
            void ShutdownOnSignal(PosixSignalContext context)
            {
                context.Cancel = true;
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
            }
            _signals =
            [
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, ShutdownOnSignal),
                PosixSignalRegistration.Create(PosixSignal.SIGINT, ShutdownOnSignal),
            ];

            desktop.Exit += (_, _) =>
            {
                foreach (PosixSignalRegistration signal in _signals)
                    signal.Dispose();
                settingsStore.TrySave(vm.CaptureSettings());

                if (OperatingSystem.IsWindows())
                    WindowsMfVirtualCamSink.ShutdownVirtualCamera();
                _host.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
