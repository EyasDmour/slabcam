using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using SlabCam.Controls;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Services;
using SlabCam.ViewModels;

namespace SlabCam.Views;

public sealed class MainWindow : Window
{
    private readonly ViewfinderControl _viewfinder = new();
    private readonly CropOverlayControl _cropOverlay = new();

    /// <summary>ViewModel property name → (reader, applier) for each control's "active" class.</summary>
    private readonly Dictionary<
        string,
        (Func<MainWindowViewModel, bool> Read, Action<bool> Apply)
    > _activeToggles = new(StringComparer.Ordinal);

    private MainWindowViewModel? _subscribedViewModel;

    public MainWindow()
    {
        this.Bind(TitleProperty, LocBinding(nameof(LocalizationService.AppTitle)));
        Icon = AppIcon.Load();
        Width = 1180;
        Height = 760;
        MinWidth = 880;
        MinHeight = 580;
        this.Bind(BackgroundProperty, this.GetResourceObservable("ThemeBackgroundBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ThemeForegroundBrush"));

        Content = BuildTree();

        DataContextChanged += OnDataContextChanged;
        KeyDown += OnWindowKeyDown;
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    // ---------------------------------------------------------------- build

    private Grid BuildTree()
    {
        var root = new Grid();

        Grid main = BuildMainLayout();
        root.Children.Add(main);

        // Help overlay sits on top of everything (same cell, added last).
        Border help = BuildHelpOverlay();
        root.Children.Add(help);

        return root;
    }

    private Grid BuildMainLayout()
    {
        var columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,16,348"),
            Margin = new Thickness(16),
        };

        // Left pane: error banner + live viewfinder + bottom controls.
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };

        Border banner = BuildErrorBanner();
        Grid.SetRow(banner, 0);
        left.Children.Add(banner);

        Border viewfinder = BuildViewfinderArea();
        Grid.SetRow(viewfinder, 1);
        left.Children.Add(viewfinder);

        Grid lensBar = BuildLensBar();
        Grid.SetRow(lensBar, 2);
        left.Children.Add(lensBar);

        Grid.SetColumn(left, 0);
        columns.Children.Add(left);

        Border sidebar = BuildSidebar();
        Grid.SetColumn(sidebar, 2);
        columns.Children.Add(sidebar);

        return columns;
    }

    private Border BuildErrorBanner()
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.Parse("#0e0e10")),
        };
        text.Bind(TextBlock.TextProperty, new Binding(nameof(MainWindowViewModel.ErrorText)));

        var dismiss = new Button
        {
            Content = "×",
            Focusable = false,
            Foreground = new SolidColorBrush(Color.Parse("#0e0e10")),
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 2),
        };
        dismiss.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.DismissErrorCommand))
        );

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
        };
        row.Children.Add(text);
        Grid.SetColumn(dismiss, 1);
        row.Children.Add(dismiss);

        var banner = new Border
        {
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(10, 8),
            Child = row,
        };
        banner.Bind(Border.IsVisibleProperty, new Binding(nameof(MainWindowViewModel.HasError)));
        banner.Bind(Border.BackgroundProperty, this.GetResourceObservable("ThemeRedBrush"));
        banner.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));
        return banner;
    }

    private Border BuildViewfinderArea()
    {
        var frame = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#09090b")),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        frame.Bind(Border.BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        frame.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));

        var layer = new Grid();
        layer.Children.Add(_viewfinder);

        _cropOverlay.Bind(
            CropOverlayControl.ContentRectProperty,
            _viewfinder.GetObservable(ViewfinderControl.ContentRectProperty)
        );
        _cropOverlay.Bind(
            CropOverlayControl.IsVisibleProperty,
            new Binding(nameof(MainWindowViewModel.ShowCropOverlay))
        );
        _cropOverlay.Bind(
            CropOverlayControl.CropXProperty,
            new Binding(nameof(MainWindowViewModel.CropX))
        );
        _cropOverlay.Bind(
            CropOverlayControl.CropYProperty,
            new Binding(nameof(MainWindowViewModel.CropY))
        );
        _cropOverlay.Bind(
            CropOverlayControl.CropWProperty,
            new Binding(nameof(MainWindowViewModel.CropW))
        );
        _cropOverlay.Bind(
            CropOverlayControl.CropHProperty,
            new Binding(nameof(MainWindowViewModel.CropH))
        );
        _cropOverlay.Bind(
            CropOverlayControl.CropActiveProperty,
            new Binding(nameof(MainWindowViewModel.CropActive))
        );
        _cropOverlay.Bind(
            CropOverlayControl.LockAspectProperty,
            new Binding(nameof(MainWindowViewModel.CropLockAspect))
        );
        _cropOverlay.Bind(
            CropOverlayControl.AccentBrushProperty,
            this.GetResourceObservable("ThemeAccentBrush")
        );
        _cropOverlay.Bind(
            CropOverlayControl.AccentForegroundBrushProperty,
            this.GetResourceObservable("ThemeAccentForegroundBrush")
        );
        _cropOverlay.CropChanged += (x, y, w, h) => ViewModel?.SetCrop(x, y, w, h);
        _cropOverlay.ResetRequested += () => ViewModel?.ResetCrop();
        layer.Children.Add(_cropOverlay);

        layer.Children.Add(BuildIdleOverlay());
        layer.Children.Add(BuildStatusPill());

        frame.Child = layer;
        return frame;
    }

    private static StackPanel BuildIdleOverlay()
    {
        var title = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#e6e6e9")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        title.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.ViewfinderTitle))
        );

        var hint = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.Parse("#9a9aa6")),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        hint.Bind(TextBlock.TextProperty, new Binding(nameof(MainWindowViewModel.ViewfinderHint)));

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 380,
            Spacing = 10,
        };
        stack.Children.Add(title);
        stack.Children.Add(hint);
        stack.Bind(IsVisibleProperty, new Binding("!" + nameof(MainWindowViewModel.HasFrame)));
        return stack;
    }

    private Border BuildStatusPill()
    {
        var pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12),
            Background = new SolidColorBrush(Color.Parse("#cc0e0e10")),
            BorderBrush = new SolidColorBrush(Color.Parse("#44ffffff")),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 5),
        };
        pill.Bind(
            Border.IsVisibleProperty,
            new Binding(nameof(MainWindowViewModel.IsStreamingOrStarting))
        );
        pill.Bind(
            Border.CornerRadiusProperty,
            this.GetResourceObservable("ThemeBadgeCornerRadius")
        );

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        row.Children.Add(StatusDot(nameof(MainWindowViewModel.IsStreaming), "ThemeGreenBrush"));
        row.Children.Add(
            StatusDot("!" + nameof(MainWindowViewModel.IsStreaming), "ThemeAccentBrush")
        );

        var status = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.Parse("#e6e6e9")),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        status.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.StatusPillText))
        );
        row.Children.Add(status);

        row.Children.Add(
            StatusBadge(nameof(MainWindowViewModel.CropActive), nameof(LocalizationService.Cropped))
        );
        row.Children.Add(
            StatusBadge(
                nameof(MainWindowViewModel.IsSpinning),
                nameof(LocalizationService.Spinning)
            )
        );
        row.Children.Add(
            StatusBadge(
                nameof(MainWindowViewModel.IsObamified),
                nameof(LocalizationService.Obamified)
            )
        );

        pill.Child = row;
        return pill;
    }

    private Border StatusDot(string visiblePath, string resourceKey)
    {
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        dot.Bind(IsVisibleProperty, new Binding(visiblePath));
        dot.Bind(Border.BackgroundProperty, this.GetResourceObservable(resourceKey));
        return dot;
    }

    private TextBlock StatusBadge(string visiblePath, string textKey)
    {
        var badge = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.Bind(IsVisibleProperty, new Binding(visiblePath));
        badge.Bind(TextBlock.TextProperty, LocBinding(textKey));
        badge.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeAccentBrush"));
        return badge;
    }

    private Grid BuildLensBar()
    {
        var bar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 12, 0, 0),
        };

        var leftControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        var stream = SlabButton(
            new Binding(nameof(MainWindowViewModel.StreamButtonText)),
            primary: true
        );
        stream.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ToggleStreamCommand))
        );
        leftControls.Children.Add(stream);

        var uw = SlabButton(LocBinding(nameof(LocalizationService.Uw)));
        uw.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.HasUltrawide)));
        uw.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.SelectPresetZoomCommand))
        );
        uw.Bind(Button.CommandParameterProperty, new Binding(nameof(MainWindowViewModel.ZoomMin)));
        RegisterActive(nameof(MainWindowViewModel.IsUwHighlighted), vm => vm.IsUwHighlighted, uw);
        leftControls.Children.Add(uw);

        var oneX = SlabButton("1x");
        oneX.Click += (_, _) => ViewModel?.SetZoom(1.0);
        RegisterActive(
            nameof(MainWindowViewModel.IsOneXHighlighted),
            vm => vm.IsOneXHighlighted,
            oneX
        );
        leftControls.Children.Add(oneX);

        var tele = SlabButton(LocBinding(nameof(LocalizationService.Tele)));
        tele.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.HasTelephoto)));
        tele.Click += (_, _) => ViewModel?.SetZoom(5.0);
        RegisterActive(
            nameof(MainWindowViewModel.IsTeleHighlighted),
            vm => vm.IsTeleHighlighted,
            tele
        );
        leftControls.Children.Add(tele);

        Grid.SetColumn(leftControls, 0);
        bar.Children.Add(leftControls);

        var version = new TextBlock
        {
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        version.Bind(TextBlock.TextProperty, new Binding(nameof(MainWindowViewModel.AppVersion)));
        version.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        Grid.SetColumn(version, 1);
        bar.Children.Add(version);

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        var lockRatio = new CheckBox
        {
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        lockRatio.Bind(
            ContentControl.ContentProperty,
            LocBinding(nameof(LocalizationService.LockCropRatio))
        );
        lockRatio.Bind(
            ToggleButton.IsCheckedProperty,
            new Binding(nameof(MainWindowViewModel.CropLockAspect)) { Mode = BindingMode.TwoWay }
        );
        rightControls.Children.Add(lockRatio);

        var resetCrop = SlabButton(LocBinding(nameof(LocalizationService.ResetCrop)));
        resetCrop.Bind(IsEnabledProperty, new Binding(nameof(MainWindowViewModel.CropActive)));
        resetCrop.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ResetCropCommand))
        );
        rightControls.Children.Add(resetCrop);

        Grid.SetColumn(rightControls, 2);
        bar.Children.Add(rightControls);

        return bar;
    }

    private Border BuildSidebar()
    {
        var panel = new StackPanel { Margin = new Thickness(12, 10), Spacing = 5 };

        panel.Children.Add(SectionHeader(nameof(LocalizationService.DeviceAndCamera)));
        panel.Children.Add(BuildDevicePicker());
        panel.Children.Add(BuildCameraPicker());
        panel.Children.Add(Divider());

        panel.Children.Add(BuildLiveControlsHeader());
        panel.Children.Add(
            BuildLabeledValue(
                nameof(LocalizationService.Zoom),
                nameof(MainWindowViewModel.ZoomLabelText)
            )
        );
        panel.Children.Add(BuildZoomSlider());
        panel.Children.Add(
            BuildToggleRow(nameof(LocalizationService.Torch), nameof(MainWindowViewModel.Torch))
        );
        panel.Children.Add(
            BuildToggleRow(nameof(LocalizationService.Mirror), nameof(MainWindowViewModel.Mirror))
        );
        panel.Children.Add(
            BuildToggleRow(nameof(LocalizationService.Flip180), nameof(MainWindowViewModel.Flip180))
        );
        panel.Children.Add(
            BuildToggleRow(
                nameof(LocalizationService.FunEffects),
                nameof(MainWindowViewModel.ShowFunEffects)
            )
        );
        panel.Children.Add(BuildFunEffectsPanel());
        panel.Children.Add(Divider());

        panel.Children.Add(SectionHeader(nameof(LocalizationService.VideoOutput)));
        panel.Children.Add(InlineLabel(nameof(LocalizationService.Orientation)));
        panel.Children.Add(BuildOrientationToggle());
        panel.Children.Add(InlineLabel(nameof(LocalizationService.AspectRatio)));
        panel.Children.Add(BuildAspectToggle());
        panel.Children.Add(BuildVideoOptions());

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = panel,
        };

        var sidebar = new Border { BorderThickness = new Thickness(1), Child = scroll };
        sidebar.Bind(Border.BackgroundProperty, this.GetResourceObservable("ThemeSurfaceBrush"));
        sidebar.Bind(Border.BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        sidebar.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));
        return sidebar;
    }

    private static Grid BuildDevicePicker()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,Auto") };

        var devices = new ComboBox { Classes = { "slab" }, Focusable = false };
        devices.Bind(
            IsEnabledProperty,
            new Binding(nameof(MainWindowViewModel.Devices) + ".Count")
        );
        devices.Bind(
            ItemsControl.ItemsSourceProperty,
            new Binding(nameof(MainWindowViewModel.Devices))
        );
        devices.Bind(
            SelectingItemsControl.SelectedItemProperty,
            new Binding(nameof(MainWindowViewModel.SelectedDevice)) { Mode = BindingMode.TwoWay }
        );
        devices.Bind(
            ComboBox.PlaceholderTextProperty,
            LocBinding(nameof(LocalizationService.NoPhoneDetected))
        );
        devices.ItemTemplate = ItemLabel<DeviceInfo>(d => d.Label);
        grid.Children.Add(devices);

        var refresh = SlabButton(LocBinding(nameof(LocalizationService.Refresh)));
        refresh.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.RefreshDevicesCommand))
        );
        Grid.SetColumn(refresh, 2);
        grid.Children.Add(refresh);

        return grid;
    }

    private static ComboBox BuildCameraPicker()
    {
        var cameras = new ComboBox { Classes = { "slab" }, Focusable = false };
        cameras.Bind(
            IsEnabledProperty,
            new Binding(nameof(MainWindowViewModel.Cameras) + ".Count")
        );
        cameras.Bind(
            ItemsControl.ItemsSourceProperty,
            new Binding(nameof(MainWindowViewModel.Cameras))
        );
        cameras.Bind(
            SelectingItemsControl.SelectedItemProperty,
            new Binding(nameof(MainWindowViewModel.SelectedCamera)) { Mode = BindingMode.TwoWay }
        );
        cameras.Bind(
            ComboBox.PlaceholderTextProperty,
            LocBinding(nameof(LocalizationService.DefaultBack))
        );
        cameras.ItemTemplate = ItemLabel<CameraInfo>(c => c.Label);
        return cameras;
    }

    private StackPanel BuildLiveControlsHeader()
    {
        var header = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Bind(TextBlock.TextProperty, LocBinding(nameof(LocalizationService.LiveControls)));
        header.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var badge = new Border
        {
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.Bind(Border.BackgroundProperty, this.GetResourceObservable("ThemeAccentBrush"));
        badge.Bind(
            Border.CornerRadiusProperty,
            this.GetResourceObservable("ThemeBadgeCornerRadius")
        );

        var badgeText = new TextBlock { FontSize = 10, FontWeight = FontWeight.Bold };
        badgeText.Bind(TextBlock.TextProperty, LocBinding(nameof(LocalizationService.Instant)));
        badgeText.Bind(
            TextBlock.ForegroundProperty,
            this.GetResourceObservable("ThemeAccentForegroundBrush")
        );
        badge.Child = badgeText;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(header);
        row.Children.Add(badge);
        return row;
    }

    private static Slider BuildZoomSlider()
    {
        var slider = new Slider
        {
            Minimum = 0.0,
            Maximum = 1.0,
            Focusable = false,
        };
        slider.Bind(
            RangeBase.ValueProperty,
            new Binding(nameof(MainWindowViewModel.ZoomSliderPosition))
            {
                Mode = BindingMode.TwoWay,
            }
        );
        return slider;
    }

    private StackPanel BuildObamaStrength()
    {
        var label = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.TextProperty, LocBinding(nameof(LocalizationService.ObamaStrength)));
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var value = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        value.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.ObamaStrengthText))
        );
        value.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeAccentBrush"));

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(label);
        Grid.SetColumn(value, 1);
        header.Children.Add(value);

        var slider = new Slider
        {
            Minimum = 0.0,
            Maximum = 1.0,
            SmallChange = 0.05,
            LargeChange = 0.1,
            Focusable = false,
        };
        slider.Bind(
            RangeBase.ValueProperty,
            new Binding(nameof(MainWindowViewModel.ObamaStrength)) { Mode = BindingMode.TwoWay }
        );
        slider.Bind(
            ToolTip.TipProperty,
            LocBinding(nameof(LocalizationService.ObamaStrengthTooltip))
        );

        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(header);
        stack.Children.Add(slider);
        return stack;
    }

    private Grid BuildTargetPicker()
    {
        var label = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.ObamifyTargetLabel))
        );
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var choose = SlabButton(LocBinding(nameof(LocalizationService.ChooseTarget)));
        choose.Padding = new Thickness(10, 4);
        choose.FontSize = 12;
        choose.Click += OnChooseTargetClicked;

        var clear = SlabButton("×");
        clear.Margin = new Thickness(4, 0, 0, 0);
        clear.Padding = new Thickness(8, 4);
        clear.FontSize = 12;
        clear.Bind(
            IsVisibleProperty,
            new Binding(nameof(MainWindowViewModel.HasCustomObamifyTarget))
        );
        clear.Bind(ToolTip.TipProperty, LocBinding(nameof(LocalizationService.ResetTargetTooltip)));
        clear.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ResetObamifyTargetCommand))
        );

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,6,Auto,Auto"),
            Margin = new Thickness(0, 2, 0, 0),
        };
        grid.Children.Add(label);
        Grid.SetColumn(choose, 2);
        grid.Children.Add(choose);
        Grid.SetColumn(clear, 3);
        grid.Children.Add(clear);
        return grid;
    }

    private Grid BuildOrientationToggle()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*") };

        var landscape = SlabButton(LocBinding(nameof(LocalizationService.Landscape)));
        landscape.HorizontalAlignment = HorizontalAlignment.Stretch;
        landscape.Click += (_, _) => ViewModel?.SetLandscapeCommand.Execute(false);
        RegisterActive(nameof(MainWindowViewModel.IsLandscape), vm => vm.IsLandscape, landscape);
        grid.Children.Add(landscape);

        var portrait = SlabButton(LocBinding(nameof(LocalizationService.Portrait)));
        portrait.HorizontalAlignment = HorizontalAlignment.Stretch;
        portrait.Click += (_, _) => ViewModel?.SetLandscapeCommand.Execute(true);
        RegisterActive(nameof(MainWindowViewModel.Portrait), vm => vm.Portrait, portrait);
        Grid.SetColumn(portrait, 2);
        grid.Children.Add(portrait);

        return grid;
    }

    private Grid BuildAspectToggle()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*") };

        (
            object Content,
            string Param,
            string Active,
            Func<MainWindowViewModel, bool> Read
        )[] options =
        [
            (
                LocBinding(nameof(LocalizationService.Native)),
                "native",
                nameof(MainWindowViewModel.IsAspectNative),
                vm => vm.IsAspectNative
            ),
            ("16:9", "16:9", nameof(MainWindowViewModel.IsAspect16x9), vm => vm.IsAspect16x9),
            ("1:1", "1:1", nameof(MainWindowViewModel.IsAspect1x1), vm => vm.IsAspect1x1),
        ];

        for (int i = 0; i < options.Length; i++)
        {
            var button = SlabButton(options[i].Content);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Bind(
                Button.CommandProperty,
                new Binding(nameof(MainWindowViewModel.SetAspectRatioCommand))
            );
            button.CommandParameter = options[i].Param;
            RegisterActive(options[i].Active, options[i].Read, button);
            Grid.SetColumn(button, i * 2);
            grid.Children.Add(button);
        }

        return grid;
    }

    private StackPanel BuildFunEffectsPanel()
    {
        var stack = new StackPanel { Spacing = 5 };

        var spin = SlabButton(LocBinding(nameof(LocalizationService.SpinThatShit)));
        spin.HorizontalAlignment = HorizontalAlignment.Stretch;
        spin.Padding = new Thickness(12, 5);
        spin.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.SpinThatShitCommand))
        );
        RegisterActive(nameof(MainWindowViewModel.IsSpinning), vm => vm.IsSpinning, spin);
        stack.Children.Add(spin);

        var obamify = SlabButton(new Binding(nameof(MainWindowViewModel.ObamifyButtonText)));
        obamify.HorizontalAlignment = HorizontalAlignment.Stretch;
        obamify.Padding = new Thickness(12, 5);
        obamify.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ToggleObamifyCommand))
        );
        obamify.Bind(ToolTip.TipProperty, LocBinding(nameof(LocalizationService.ObamifyTooltip)));
        RegisterActive(nameof(MainWindowViewModel.IsObamified), vm => vm.IsObamified, obamify);
        stack.Children.Add(obamify);

        stack.Children.Add(BuildObamaStrength());
        stack.Children.Add(BuildTargetPicker());
        stack.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.ShowFunEffects)));
        return stack;
    }

    private Grid BuildVideoOptions()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,8,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            RowSpacing = 6,
            Margin = new Thickness(0, 2, 0, 0),
        };

        grid.Children.Add(
            BuildOptionColumn(
                0,
                0,
                nameof(LocalizationService.Resolution),
                nameof(MainWindowViewModel.ResolutionOptions),
                nameof(MainWindowViewModel.SelectedResolution),
                ItemLabel<PresetOption>(o => o.Label, trim: false)
            )
        );

        grid.Children.Add(
            BuildOptionColumn(
                0,
                2,
                nameof(LocalizationService.FrameRate),
                nameof(MainWindowViewModel.FpsOptions),
                nameof(MainWindowViewModel.SelectedFps),
                ItemLabel<IntOption>(o => o.Label, trim: false)
            )
        );

        grid.Children.Add(
            BuildOptionColumn(
                1,
                0,
                nameof(LocalizationService.Bitrate),
                nameof(MainWindowViewModel.BitrateOptions),
                nameof(MainWindowViewModel.SelectedBitrate),
                ItemLabel<IntOption>(o => o.Label, trim: false)
            )
        );

        grid.Children.Add(
            BuildOptionColumn(
                1,
                2,
                nameof(LocalizationService.Codec),
                nameof(MainWindowViewModel.CodecOptions),
                nameof(MainWindowViewModel.SelectedCodec),
                ItemLabel<PresetOption>(o => o.Label, trim: false)
            )
        );

        var hint = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        };
        hint.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.PriorityHintText))
        );
        hint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        Grid.SetRow(hint, 2);
        Grid.SetColumnSpan(hint, 3);
        grid.Children.Add(hint);

        return grid;
    }

    private StackPanel BuildOptionColumn(
        int row,
        int column,
        string labelKey,
        string itemsPath,
        string selectedPath,
        IDataTemplate template
    )
    {
        var label = new TextBlock { FontSize = 12 };
        label.Bind(TextBlock.TextProperty, LocBinding(labelKey));
        label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var combo = new ComboBox
        {
            Classes = { "slab" },
            Focusable = false,
            ItemTemplate = template,
        };
        combo.Bind(ItemsControl.ItemsSourceProperty, new Binding(itemsPath));
        combo.Bind(
            SelectingItemsControl.SelectedItemProperty,
            new Binding(selectedPath) { Mode = BindingMode.TwoWay }
        );

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(label);
        stack.Children.Add(combo);
        Grid.SetRow(stack, row);
        Grid.SetColumn(stack, column);
        return stack;
    }

    private Border BuildHelpOverlay()
    {
        var backdrop = new Border { Background = new SolidColorBrush(Color.Parse("#88000000")) };
        backdrop.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.IsHelpOpen)));
        backdrop.PointerPressed += OnHelpBackdropPressed;

        var title = new TextBlock { FontSize = 18, FontWeight = FontWeight.Bold };
        title.Bind(TextBlock.TextProperty, LocBinding(nameof(LocalizationService.Shortcuts)));

        var rows = new ItemsControl();
        rows.Bind(
            ItemsControl.ItemsSourceProperty,
            new Binding(nameof(MainWindowViewModel.ShortcutItems))
        );
        rows.ItemTemplate = new FuncDataTemplate<ShortcutRow>(
            (row, _) =>
            {
                var keys = new TextBlock { FontWeight = FontWeight.Bold };
                keys.Bind(TextBlock.TextProperty, new Binding(nameof(ShortcutRow.Keys)));
                keys.Bind(
                    TextBlock.ForegroundProperty,
                    this.GetResourceObservable("ThemeAccentBrush")
                );

                var description = new TextBlock();
                description.Bind(
                    TextBlock.TextProperty,
                    new Binding(nameof(ShortcutRow.Description))
                );

                var line = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("72,*"),
                    ColumnSpacing = 20,
                    Margin = new Thickness(0, 3),
                };
                line.Children.Add(keys);
                Grid.SetColumn(description, 1);
                line.Children.Add(description);
                return line;
            },
            false
        );

        var credit = new TextBlock { FontSize = 11 };
        credit.Bind(TextBlock.TextProperty, LocBinding(nameof(LocalizationService.ObamifyCredit)));
        credit.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var cardStack = new StackPanel { Spacing = 10 };
        cardStack.Children.Add(title);
        cardStack.Children.Add(rows);
        cardStack.Children.Add(Divider(new Thickness(0, 4, 0, 0)));
        cardStack.Children.Add(credit);

        var card = new Border
        {
            Padding = new Thickness(24),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = cardStack,
        };
        card.PointerPressed += OnHelpCardPressed;
        card.Bind(Border.BackgroundProperty, this.GetResourceObservable("ThemeBackgroundBrush"));
        card.Bind(Border.BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        card.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));

        backdrop.Child = card;
        return backdrop;
    }

    // -------------------------------------------------------------- helpers

    private static Button SlabButton(object? content, bool primary = false)
    {
        var button = new Button { Focusable = false, Classes = { "slab" } };
        if (primary)
            button.Classes.Add("primary");

        // Content is either a binding into the ViewModel ("{Binding X}") or a literal ("1x").
        if (content is BindingBase binding)
            button.Bind(ContentControl.ContentProperty, binding);
        else
            button.Content = content;

        return button;
    }

    private static Binding LocBinding(string key) =>
        new($"{nameof(MainWindowViewModel.Loc)}.{key}");

    private TextBlock SectionHeader(string key)
    {
        var text = new TextBlock { FontSize = 13, FontWeight = FontWeight.Bold };
        text.Bind(TextBlock.TextProperty, LocBinding(key));
        text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        return text;
    }

    private TextBlock InlineLabel(string key)
    {
        var text = new TextBlock { FontSize = 12 };
        text.Bind(TextBlock.TextProperty, LocBinding(key));
        text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        return text;
    }

    private Grid BuildLabeledValue(string labelKey, string valuePath)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.TextProperty, LocBinding(labelKey));

        var value = new TextBlock
        {
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        value.Bind(TextBlock.TextProperty, new Binding(valuePath));
        value.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeAccentBrush"));

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 2, 0, 0),
        };
        grid.Children.Add(label);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        return grid;
    }

    private static Grid BuildToggleRow(string labelKey, string path)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.TextProperty, LocBinding(labelKey));

        var toggle = new ToggleSwitch
        {
            Focusable = false,
            OnContent = "",
            OffContent = "",
        };
        toggle.Bind(
            ToggleButton.IsCheckedProperty,
            new Binding(path) { Mode = BindingMode.TwoWay }
        );

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 24 };
        grid.Children.Add(label);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(toggle);
        return grid;
    }

    private Border Divider(Thickness? margin = null)
    {
        var line = new Border { Height = 1, Margin = margin ?? new Thickness(0, 2) };
        line.Bind(Border.BackgroundProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        return line;
    }

    private static FuncDataTemplate<T> ItemLabel<T>(Func<T, string?> selector, bool trim = true) =>
        new(
            (item, _) =>
                new TextBlock
                {
                    // The selected-content presenter passes null while nothing is selected — the old
                    // compiled XAML bindings tolerated that silently, so the template must too.
                    Text = item is null ? null : selector(item),
                    TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None,
                },
            false
        );

    private void RegisterActive(
        string propertyName,
        Func<MainWindowViewModel, bool> read,
        Control control
    ) => _activeToggles[propertyName] = (read, on => ToggleClass(control, "active", on));

    private static void ToggleClass(Control control, string name, bool on)
    {
        if (on == control.Classes.Contains(name))
            return;

        if (on)
            control.Classes.Add(name);
        else
            control.Classes.Remove(name);
    }

    // ------------------------------------------------------------- behaviour

    public void SaveScreenshot(string path)
    {
        var pixelSize = new PixelSize(
            Math.Max(1, (int)Math.Ceiling(Bounds.Width)),
            Math.Max(1, (int)Math.Ceiling(Bounds.Height))
        );
        using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        rtb.Render(this);
        rtb.Save(path, PngBitmapEncoderOptions.Default);
    }

    public void TriggerShortcutByToken(string token)
    {
        if (ViewModel is null)
            return;

        switch (token)
        {
            case "?":
                ViewModel.ToggleHelpCommand.Execute(null);
                break;
            case "Escape":
                ViewModel.CloseHelpCommand.Execute(null);
                break;
            case "Space":
                ViewModel.ToggleStreamCommand.Execute(null);
                break;
            case "M":
                ViewModel.ToggleMirrorCommand.Execute(null);
                break;
            case "U":
                ViewModel.ToggleFlip180Command.Execute(null);
                break;
            case "P":
                ViewModel.TogglePortraitCommand.Execute(null);
                break;
            case "T":
                ViewModel.ToggleTorchCommand.Execute(null);
                break;
            case "S":
                ViewModel.SpinThatShitCommand.Execute(null);
                break;
            case "O":
                ViewModel.ToggleObamifyCommand.Execute(null);
                break;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel.PreviewFrame -= OnPreviewFrame;
            _subscribedViewModel.PreviewCleared -= OnPreviewCleared;
            _subscribedViewModel.QuitRequested -= Close;
            _subscribedViewModel = null;
        }

        if (ViewModel is not { } vm)
            return;

        _subscribedViewModel = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        vm.PreviewFrame += OnPreviewFrame;
        vm.PreviewCleared += OnPreviewCleared;
        vm.QuitRequested += Close;

        // Re-sync every "active" class with the fresh ViewModel.
        foreach (
            (Func<MainWindowViewModel, bool> read, Action<bool> apply) in _activeToggles.Values
        )
            apply(read(vm));
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (
            e.PropertyName is { } name
            && _activeToggles.TryGetValue(
                name,
                out (Func<MainWindowViewModel, bool> Read, Action<bool> Apply) toggle
            )
            && ViewModel is { } vm
        )
        {
            toggle.Apply(toggle.Read(vm));
        }
    }

    private void OnPreviewFrame(ReadOnlySpan<byte> bgra, FrameDimensions dims) =>
        _viewfinder.EnqueueFrame(bgra, dims);

    private void OnPreviewCleared() => _viewfinder.ClearFrame();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        if (vm.IsHelpOpen && e.Key == Key.Escape)
        {
            vm.CloseHelpCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (
            e.KeySymbol == "?"
            || (e.Key == Key.OemQuestion && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        )
        {
            vm.ToggleHelpCommand.Execute(null);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                vm.ToggleStreamCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.P:
                vm.TogglePortraitCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.M:
                vm.ToggleMirrorCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.U:
                vm.ToggleFlip180Command.Execute(null);
                e.Handled = true;
                break;
            case Key.T:
                vm.ToggleTorchCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Add:
            case Key.OemPlus:
                vm.StepZoomCommand.Execute(true);
                e.Handled = true;
                break;
            case Key.Subtract:
            case Key.OemMinus:
                vm.StepZoomCommand.Execute(false);
                e.Handled = true;
                break;
            case Key.R:
                vm.ResetCropCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.S:
                vm.SpinThatShitCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.O:
                vm.ToggleObamifyCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F5:
                _ = vm.RefreshDevicesAsync();
                e.Handled = true;
                break;
            case Key.Q:
                Close();
                e.Handled = true;
                break;
        }
    }

    private void OnHelpBackdropPressed(object? sender, PointerPressedEventArgs e) =>
        ViewModel?.CloseHelpCommand.Execute(null);

    private void OnHelpCardPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private async void OnChooseTargetClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = vm.Loc["Select Obamify Target Image"],
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(vm.Loc["Image Files"])
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif"],
                    },
                ],
            }
        );

        if (files.Count == 0)
            return;

        IStorageFile file = files[0];
        Bitmap? bitmap = null;
        try
        {
            await using Stream stream = await file.OpenReadAsync();
            bitmap = new Bitmap(stream);
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            vm.ErrorText = ex.Message;
            return;
        }

        var dialog = new TargetCropDialog(bitmap, vm.Loc);
        ObamifyTarget? target = await dialog.ShowDialog<ObamifyTarget?>(this);
        if (target is not null)
            vm.SetCustomObamifyTarget(target, file.Name);
    }
}
