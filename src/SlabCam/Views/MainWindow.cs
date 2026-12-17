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
using Avalonia.Threading;
using SlabCam.Controls;
using SlabCam.Effects;
using SlabCam.Models;
using SlabCam.Platform;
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
        this.Bind(TitleProperty, LabelBinding(nameof(Labels.AppTitle)));
        Icon = AppIcon.Load();
        Width = 1180;
        Height = 760;
        MinWidth = SidebarOnlyWidth;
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

    private const double LayoutMargin = 16;
    private const double SidebarWidth = 348;
    private const double SidebarOnlyWidth = SidebarWidth + 2 * LayoutMargin;
    private const double StackMaxWidth = 800;
    private const double StackedPreviewMinHeight = 200;
    private const double StackedSidebarMinHeight = 280;

    // Alone, the sidebar stays readable on a wide window instead of stretching edge to edge.
    private const double WideSidebarMaxWidth = 760;

    private readonly Grid _workspace = new()
    {
        ColumnDefinitions = new ColumnDefinitions("*,0,0"),
        RowDefinitions = new RowDefinitions("*,0,0"),
    };
    private Border? _viewfinderFrame;
    private (bool Hidden, bool Stacked)? _workspaceState;
    private double _widthWithPreview = 1180;
    private Action? _releaseResize;

    private Grid BuildMainLayout()
    {
        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Margin = new Thickness(LayoutMargin),
        };

        Border banner = BuildErrorBanner();
        layout.Children.Add(banner);

        _viewfinderFrame = BuildViewfinderArea();
        _viewfinderFrame.Bind(
            IsVisibleProperty,
            new Binding("!" + nameof(MainWindowViewModel.HidePreview))
        );
        _workspace.Children.Add(_viewfinderFrame);

        Border sidebar = BuildSidebar();
        _workspace.Children.Add(sidebar);

        _workspace.SizeChanged += (_, e) => UpdateWorkspaceLayout(e.NewSize);
        ArrangeWorkspace(previewHidden: false, stacked: false);
        Grid.SetRow(_workspace, 1);
        layout.Children.Add(_workspace);
        return layout;
    }

    // Stack preview above controls when the workspace is portrait or too narrow for a sidebar beside it.
    internal static bool ShouldStackLayout(double width, double height) =>
        width > 0 && height > 0 && (width < StackMaxWidth || width < height);

    private void UpdateWorkspaceLayout(Size size)
    {
        bool hidden = ViewModel?.HidePreview ?? false;
        ArrangeWorkspace(hidden, !hidden && ShouldStackLayout(size.Width, size.Height));
    }

    // Side-by-side when wide, preview over controls when portrait/narrow, controls alone when hidden.
    private void ArrangeWorkspace(bool previewHidden, bool stacked)
    {
        if (_workspaceState == (previewHidden, stacked))
            return;
        _workspaceState = (previewHidden, stacked);

        ColumnDefinitions columns = _workspace.ColumnDefinitions;
        RowDefinitions rows = _workspace.RowDefinitions;

        if (previewHidden)
        {
            columns[0].Width = GridLength.Star;
            columns[1].Width = new GridLength(0);
            columns[2].Width = new GridLength(0);
            rows[0].Height = GridLength.Star;
            rows[0].MinHeight = 0;
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);
            rows[2].MinHeight = 0;
            Grid.SetColumn(_sidebar, 0);
            Grid.SetRow(_sidebar, 0);
            _sidebar.MaxWidth = WideSidebarMaxWidth;
        }
        else if (stacked)
        {
            columns[0].Width = GridLength.Star;
            columns[1].Width = new GridLength(0);
            columns[2].Width = new GridLength(0);
            rows[0].Height = GridLength.Star;
            rows[0].MinHeight = StackedPreviewMinHeight;
            rows[1].Height = new GridLength(LayoutMargin);
            rows[2].Height = GridLength.Star;
            rows[2].MinHeight = StackedSidebarMinHeight;
            Grid.SetColumn(_sidebar, 0);
            Grid.SetRow(_sidebar, 2);
            _sidebar.MaxWidth = double.PositiveInfinity;
        }
        else
        {
            columns[0].Width = GridLength.Star;
            columns[1].Width = new GridLength(LayoutMargin);
            columns[2].Width = new GridLength(SidebarWidth);
            rows[0].Height = GridLength.Star;
            rows[0].MinHeight = 0;
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);
            rows[2].MinHeight = 0;
            Grid.SetColumn(_sidebar, 2);
            Grid.SetRow(_sidebar, 0);
            _sidebar.MaxWidth = double.PositiveInfinity;
        }

        if (_viewfinderFrame is not null)
        {
            Grid.SetColumn(_viewfinderFrame, 0);
            Grid.SetRow(_viewfinderFrame, 0);
        }
    }

    // Shrinks the window to the sidebar when the preview is hidden, and grows it back after.
    private async void ApplyPreviewHidden(bool hidden)
    {
        // Put back the real size limits before changing them, so min never passes max.
        _releaseResize?.Invoke();
        Size size = _workspace.Bounds.Size;
        ArrangeWorkspace(hidden, !hidden && ShouldStackLayout(size.Width, size.Height));

        double width;
        if (hidden)
        {
            if (ClientSize.Width > SidebarOnlyWidth)
                _widthWithPreview = ClientSize.Width;
            width = SidebarOnlyWidth;
        }
        else
        {
            width = Math.Max(ClientSize.Width, _widthWithPreview);
        }
        if (Math.Abs(ClientSize.Width - width) < 1)
            return;

        // Hyprland sizes its windows itself: a tiled one keeps its tile, and a floating one
        // ignores the app's own resize but honours its size limits.
        bool? floating = await Hyprland.IsWindowFloatingAsync();
        if (ViewModel?.HidePreview != hidden)
            return; // switched back while asking
        if (floating is true)
            ResizeByLimits(width);
        else if (floating is null && WindowState == WindowState.Normal)
            Width = width;
    }

    // Pins the size limits to the new width until Hyprland has applied them, then puts them back.
    // Hyprland ignores limits that leave a side unbounded, so the height is pinned as it is.
    // Min is pinned before max and max restored before min, so min never passes max.
    private void ResizeByLimits(double width)
    {
        (double minW, double minH, double maxW, double maxH) = (
            MinWidth,
            MinHeight,
            MaxWidth,
            MaxHeight
        );
        double height = ClientSize.Height;
        (MinWidth, MinHeight) = (width, height);
        (MaxWidth, MaxHeight) = (width, height);

        IDisposable? timeout = null;
        void Release()
        {
            timeout?.Dispose();
            _releaseResize = null;
            (MaxWidth, MaxHeight) = (maxW, maxH);
            (MinWidth, MinHeight) = (minW, minH);
        }
        _releaseResize = Release;
        timeout = DispatcherTimer.RunOnce(Release, TimeSpan.FromSeconds(0.5));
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
            Margin = new Thickness(0, 0, 0, LayoutMargin),
            Padding = new Thickness(10, 8),
            Child = row,
        };
        banner.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.HasError)));
        banner.Bind(BackgroundProperty, this.GetResourceObservable("ThemeRedBrush"));
        banner.Bind(CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));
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
        frame.Bind(BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        frame.Bind(CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));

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
            IsVisibleProperty,
            new Binding(nameof(MainWindowViewModel.IsStreamingOrStarting))
        );
        pill.Bind(CornerRadiusProperty, this.GetResourceObservable("ThemeBadgeCornerRadius"));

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
            StatusBadge(nameof(MainWindowViewModel.CropActive), nameof(Labels.Cropped))
        );
        row.Children.Add(
            StatusBadge(nameof(MainWindowViewModel.IsSpinning), nameof(Labels.Spinning))
        );
        row.Children.Add(
            StatusBadge(nameof(MainWindowViewModel.IsObamified), nameof(Labels.Obamified))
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
        dot.Bind(BackgroundProperty, this.GetResourceObservable(resourceKey));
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
        badge.Bind(TextBlock.TextProperty, LabelBinding(textKey));
        badge.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeAccentBrush"));
        return badge;
    }

    private StackPanel BuildZoomPresets()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var uw = SlabButton(LabelBinding(nameof(Labels.Uw)));
        uw.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.HasUltrawide)));
        uw.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.SelectPresetZoomCommand))
        );
        uw.Bind(Button.CommandParameterProperty, new Binding(nameof(MainWindowViewModel.ZoomMin)));
        RegisterActive(nameof(MainWindowViewModel.IsUwHighlighted), vm => vm.IsUwHighlighted, uw);
        row.Children.Add(uw);

        var oneX = SlabButton("1x");
        oneX.Click += (_, _) => ViewModel?.SetZoom(1.0);
        RegisterActive(
            nameof(MainWindowViewModel.IsOneXHighlighted),
            vm => vm.IsOneXHighlighted,
            oneX
        );
        row.Children.Add(oneX);

        var tele = SlabButton(LabelBinding(nameof(Labels.Tele)));
        tele.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.HasTelephoto)));
        tele.Click += (_, _) => ViewModel?.SetZoom(5.0);
        RegisterActive(
            nameof(MainWindowViewModel.IsTeleHighlighted),
            vm => vm.IsTeleHighlighted,
            tele
        );
        row.Children.Add(tele);

        // Slimmer than other buttons, so all three fit beside the crop controls with room between.
        foreach (Control preset in row.Children)
            ((Button)preset).Padding = new Thickness(10, 7);
        return row;
    }

    // Lens presets on the left, crop controls on the right.
    private Grid BuildZoomAndCropRow()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,8,Auto") };
        row.ColumnDefinitions[1].MinWidth = 10;
        row.Children.Add(BuildZoomPresets());

        var lockRatio = new CheckBox
        {
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        lockRatio.Bind(ContentControl.ContentProperty, LabelBinding(nameof(Labels.LockCropRatio)));
        lockRatio.Bind(
            ToggleButton.IsCheckedProperty,
            new Binding(nameof(MainWindowViewModel.CropLockAspect)) { Mode = BindingMode.TwoWay }
        );
        lockRatio.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.LockCropRatioTooltip)));
        Grid.SetColumn(lockRatio, 2);
        row.Children.Add(lockRatio);

        var resetCrop = SlabButton(LabelBinding(nameof(Labels.ResetCrop)));
        resetCrop.Bind(IsEnabledProperty, new Binding(nameof(MainWindowViewModel.CropActive)));
        resetCrop.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ResetCropCommand))
        );
        resetCrop.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.ResetCropTooltip)));
        Grid.SetColumn(resetCrop, 4);
        row.Children.Add(resetCrop);
        return row;
    }

    // Pinned under the scrolling settings, so Start/Stop is always in reach.
    private StackPanel BuildSidebarFooter()
    {
        var footer = new StackPanel { Margin = new Thickness(12, 0, 12, 10), Spacing = 6 };
        footer.Children.Add(Divider(new Thickness(0, 0, 0, 2)));
        footer.Children.Add(
            BuildToggleRow(nameof(Labels.HidePreview), nameof(MainWindowViewModel.HidePreview))
        );

        var status = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
        status.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.StatusPillText))
        );
        status.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.ShowSidebarStatus)));
        status.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        footer.Children.Add(status);

        var stream = SlabButton(
            new Binding(nameof(MainWindowViewModel.StreamButtonText)),
            primary: true
        );
        stream.HorizontalAlignment = HorizontalAlignment.Stretch;
        stream.HorizontalContentAlignment = HorizontalAlignment.Center;
        stream.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ToggleStreamCommand))
        );
        footer.Children.Add(stream);

        var version = new TextBlock
        {
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        version.Bind(TextBlock.TextProperty, new Binding(nameof(MainWindowViewModel.AppVersion)));
        version.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        footer.Children.Add(version);
        return footer;
    }

    private readonly Border _sidebar = new() { BorderThickness = new Thickness(1) };

    // Device, live and output sections; side by side once the sidebar is wide enough for two.
    private readonly Grid _sections = new()
    {
        Margin = new Thickness(12, 4, 12, 10),
        ColumnDefinitions = new ColumnDefinitions("*,0,0"),
        RowDefinitions = new RowDefinitions("Auto,Auto,*"),
    };
    private const double TwoColumnWidth = 640;

    private Border BuildSidebar()
    {
        // Zoom and crop stay in reach while the rest scrolls.
        var top = new StackPanel { Margin = new Thickness(12, 10, 12, 6), Spacing = 5 };
        top.Children.Add(BuildZoomHeader());
        top.Children.Add(BuildZoomSlider());
        top.Children.Add(BuildZoomAndCropRow());
        top.Children.Add(Divider(new Thickness(0, 4, 0, 0)));

        var device = new StackPanel { Spacing = 5 };
        device.Children.Add(SectionHeader(nameof(Labels.DeviceAndCamera)));
        device.Children.Add(BuildDevicePicker());
        device.Children.Add(BuildPairButton());
        device.Children.Add(BuildCameraPicker());

        var live = new StackPanel { Spacing = 5 };
        live.Children.Add(BuildToggleRow(nameof(Labels.Torch), nameof(MainWindowViewModel.Torch)));
        live.Children.Add(
            BuildToggleRow(nameof(Labels.Mirror), nameof(MainWindowViewModel.Mirror))
        );
        live.Children.Add(
            BuildToggleRow(nameof(Labels.Flip180), nameof(MainWindowViewModel.Flip180))
        );
        live.Children.Add(
            BuildToggleRow(nameof(Labels.FunEffects), nameof(MainWindowViewModel.ShowFunEffects))
        );
        live.Children.Add(BuildFunEffectsPanel());

        var output = new StackPanel { Spacing = 5 };
        output.Children.Add(SectionHeader(nameof(Labels.VideoOutput)));
        output.Children.Add(InlineLabel(nameof(Labels.Orientation)));
        output.Children.Add(BuildOrientationToggle());
        output.Children.Add(InlineLabel(nameof(Labels.AspectRatio)));
        output.Children.Add(BuildAspectToggle());
        output.Children.Add(BuildVideoOptions());

        _sections.Children.Add(device);
        _sections.Children.Add(live);
        _sections.Children.Add(output);
        ArrangeSections(twoColumns: false);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            BringIntoViewOnFocusChange = false,
            Content = _sections,
        };
        scroll.AddHandler(Control.RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        scroll.SizeChanged += (_, e) => ArrangeSections(e.NewSize.Width >= TwoColumnWidth);

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        body.Children.Add(top);
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        StackPanel footer = BuildSidebarFooter();
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        _sidebar.Child = body;
        _sidebar.Bind(BackgroundProperty, this.GetResourceObservable("ThemeSurfaceBrush"));
        _sidebar.Bind(BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        _sidebar.Bind(CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));
        return _sidebar;
    }

    // The zoom readout shares the header line, so the pinned part stays short.
    private Grid BuildZoomHeader()
    {
        var label = InlineLabel(nameof(Labels.Zoom));
        label.VerticalAlignment = VerticalAlignment.Center;
        var value = new TextBlock
        {
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        value.Bind(TextBlock.TextProperty, new Binding(nameof(MainWindowViewModel.ZoomLabelText)));
        value.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeAccentBrush"));

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,6,Auto") };
        header.Children.Add(BuildLiveControlsHeader());
        Grid.SetColumn(label, 1);
        header.Children.Add(label);
        Grid.SetColumn(value, 3);
        header.Children.Add(value);
        return header;
    }

    // Device over output, then live: below them in one column, beside them in two.
    private void ArrangeSections(bool twoColumns)
    {
        Control device = _sections.Children[0];
        Control live = _sections.Children[1];
        Control output = _sections.Children[2];
        ColumnDefinitions columns = _sections.ColumnDefinitions;
        columns[1].Width = new GridLength(twoColumns ? 20 : 0);
        columns[2].Width = twoColumns ? GridLength.Star : new GridLength(0);

        Grid.SetRow(output, 1);
        Grid.SetColumn(live, twoColumns ? 2 : 0);
        Grid.SetRow(live, twoColumns ? 0 : 2);
        Grid.SetRowSpan(live, twoColumns ? 3 : 1);
        device.Margin = new Thickness(0, 0, 0, 12);
        output.Margin = new Thickness(0, 0, 0, twoColumns ? 0 : 12);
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
            LabelBinding(nameof(Labels.NoPhoneDetected))
        );
        devices.ItemTemplate = ItemLabel<DeviceInfo>(d => d.Label);
        grid.Children.Add(devices);

        var refresh = SlabButton(LabelBinding(nameof(Labels.Refresh)));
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
        cameras.Bind(ComboBox.PlaceholderTextProperty, LabelBinding(nameof(Labels.DefaultBack)));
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
        header.Bind(TextBlock.TextProperty, LabelBinding(nameof(Labels.LiveControls)));
        header.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var badge = new Border
        {
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.Bind(BackgroundProperty, this.GetResourceObservable("ThemeAccentBrush"));
        badge.Bind(CornerRadiusProperty, this.GetResourceObservable("ThemeBadgeCornerRadius"));

        var badgeText = new TextBlock { FontSize = 10, FontWeight = FontWeight.Bold };
        badgeText.Bind(TextBlock.TextProperty, LabelBinding(nameof(Labels.Instant)));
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
        label.Bind(TextBlock.TextProperty, LabelBinding(nameof(Labels.ObamaStrength)));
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
        slider.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.ObamaStrengthTooltip)));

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

        var choose = SlabButton(LabelBinding(nameof(Labels.ChooseTarget)));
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
        clear.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.ResetTargetTooltip)));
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

        var landscape = SlabButton(LabelBinding(nameof(Labels.Landscape)));
        landscape.HorizontalAlignment = HorizontalAlignment.Stretch;
        landscape.Click += (_, _) => ViewModel?.SetLandscapeCommand.Execute(false);
        RegisterActive(nameof(MainWindowViewModel.IsLandscape), vm => vm.IsLandscape, landscape);
        grid.Children.Add(landscape);

        var portrait = SlabButton(LabelBinding(nameof(Labels.Portrait)));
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
                LabelBinding(nameof(Labels.Native)),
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
        var stack = new StackPanel { Spacing = 6 };

        var spin = EffectButton(LabelBinding(nameof(Labels.SpinThatShit)));
        spin.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.SpinThatShitCommand))
        );
        RegisterActive(nameof(MainWindowViewModel.IsSpinning), vm => vm.IsSpinning, spin);

        // Deal With It needs a face, so it only shows with computer vision on.
        var dealWithIt = EffectButton(
            new Binding(nameof(MainWindowViewModel.DealWithItButtonText))
        );
        dealWithIt.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.DealWithItCommand))
        );
        dealWithIt.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.DealWithItTooltip)));
        dealWithIt.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.ComputerVision)));
        RegisterActive(
            nameof(MainWindowViewModel.IsDealingWithIt),
            vm => vm.IsDealingWithIt,
            dealWithIt
        );
        stack.Children.Add(
            new UniformGrid
            {
                Rows = 1,
                ColumnSpacing = 6,
                Children = { spin, dealWithIt },
            }
        );
        stack.Children.Add(
            CommonSliders(nameof(Labels.DealWithIt), nameof(MainWindowViewModel.ComputerVision))
        );

        var obamify = EffectButton(new Binding(nameof(MainWindowViewModel.ObamifyButtonText)));
        obamify.Bind(
            Button.CommandProperty,
            new Binding(nameof(MainWindowViewModel.ToggleObamifyCommand))
        );
        obamify.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.ObamifyTooltip)));
        RegisterActive(nameof(MainWindowViewModel.IsObamified), vm => vm.IsObamified, obamify);
        stack.Children.Add(obamify);
        var obamifyTweaks = new StackPanel { Spacing = 5, Margin = new Thickness(12, 0, 0, 4) };
        obamifyTweaks.Children.Add(BuildObamaStrength());
        obamifyTweaks.Children.Add(BuildTargetPicker());
        stack.Children.Add(obamifyTweaks);

        var computerVision = BuildToggleRow(
            nameof(Labels.ComputerVision),
            nameof(MainWindowViewModel.ComputerVision)
        );
        computerVision.Bind(
            ToolTip.TipProperty,
            LabelBinding(nameof(Labels.ComputerVisionTooltip))
        );
        stack.Children.Add(computerVision);

        var vision = new StackPanel { Spacing = 5 };
        vision.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.ComputerVision)));
        vision.Children.Add(CommonSliders(nameof(Labels.TuneTracking), visibleWhen: null));
        AddVisionToggle(vision, nameof(Labels.FaceFollow), nameof(MainWindowViewModel.FaceFollow));
        AddVisionToggle(vision, nameof(Labels.BigHead), nameof(MainWindowViewModel.BigHead));
        Grid slap = AddVisionToggle(
            vision,
            nameof(Labels.SlapToSpin),
            nameof(MainWindowViewModel.SlapToSpin)
        );
        slap.Bind(ToolTip.TipProperty, LabelBinding(nameof(Labels.SlapToSpinTooltip)));
        vision.Children.Add(
            BuildToggleRow(nameof(Labels.ShowTracking), nameof(MainWindowViewModel.ShowTracking))
        );
        vision.Children.Add(
            BuildToggleRow(nameof(Labels.ShowTuning), nameof(MainWindowViewModel.ShowTuning))
        );
        _tuningPanel.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.ShowTuning)));
        vision.Children.Add(_tuningPanel);
        stack.Children.Add(vision);
        stack.Bind(IsVisibleProperty, new Binding(nameof(MainWindowViewModel.ShowFunEffects)));
        return stack;
    }

    private static Button EffectButton(object content)
    {
        var button = SlabButton(content);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.Padding = new Thickness(12, 5);
        return button;
    }

    // A vision effect's switch, with its common sliders right under it while it is on.
    private Grid AddVisionToggle(Panel panel, string labelKey, string path)
    {
        Grid toggle = BuildToggleRow(labelKey, path);
        panel.Children.Add(toggle);
        panel.Children.Add(CommonSliders(labelKey, path));
        return toggle;
    }

    private readonly StackPanel _tuningPanel = new()
    {
        Spacing = 2,
        Margin = new Thickness(0, 4, 0, 0),
    };

    // Sliders for an effect's common parameters, right under it; filled once the view model is set.
    private readonly Dictionary<string, StackPanel> _commonSliders = [];

    private StackPanel CommonSliders(string groupKey, string? visibleWhen)
    {
        var panel = new StackPanel { Spacing = 2, Margin = new Thickness(12, 0, 0, 4) };
        if (visibleWhen is not null)
            panel.Bind(IsVisibleProperty, new Binding(visibleWhen));
        _commonSliders[groupKey] = panel;
        return panel;
    }

    // One slider per effect parameter, binding straight to it so changes apply live. Common ones
    // sit under their effect; the Tune Effects panel holds the rest.
    private void BuildTuningSliders(IReadOnlyList<TuningGroup> groups)
    {
        _tuningPanel.Children.Clear();
        foreach (StackPanel panel in _commonSliders.Values)
            panel.Children.Clear();

        foreach (TuningGroup group in groups)
        {
            // A group with no place under an effect keeps all its sliders in the panel.
            IEnumerable<TuningParameter> rest = group.Parameters;
            if (_commonSliders.TryGetValue(group.LabelKey, out StackPanel? common))
            {
                common.Children.Add(SliderPairs(group.Parameters.Where(p => p.IsCommon)));
                rest = group.Parameters.Where(p => !p.IsCommon);
            }
            if (!rest.Any())
                continue;

            var title = new TextBlock
            {
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            title.Bind(TextBlock.TextProperty, LabelBinding(group.LabelKey));
            var reset = SlabButton(LabelBinding(nameof(Labels.ResetTuning)));
            reset.Padding = new Thickness(8, 1);
            reset.Click += (_, _) => group.ResetToDefaults();
            var header = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(0, 6, 0, 0),
            };
            header.Children.Add(title);
            Grid.SetColumn(reset, 1);
            header.Children.Add(reset);
            _tuningPanel.Children.Add(header);

            foreach (TuningParameter p in rest)
                _tuningPanel.Children.Add(BuildSlider(p));
        }
    }

    // An effect's few sliders, two to a row so they don't crowd out the switches between them.
    private static Grid SliderPairs(IEnumerable<TuningParameter> parameters)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*") };
        int i = 0;
        foreach (TuningParameter p in parameters)
        {
            if (i % 2 == 0)
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            StackPanel slider = BuildSlider(p);
            Grid.SetRow(slider, i / 2);
            Grid.SetColumn(slider, i % 2 * 2);
            grid.Children.Add(slider);
            i++;
        }
        // An odd one out takes the whole last row.
        if (i % 2 == 1)
            Grid.SetColumnSpan(grid.Children[^1], 3);
        return grid;
    }

    private static StackPanel BuildSlider(TuningParameter p)
    {
        var label = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        label.Bind(TextBlock.TextProperty, LabelBinding(p.LabelKey));
        var value = new TextBlock
        {
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        value.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(TuningParameter.ValueText)) { Source = p }
        );
        var slider = new Slider
        {
            Minimum = p.Min,
            Maximum = p.Max,
            Margin = new Thickness(0, -6, 0, -2),
            TickFrequency = p.Step,
            IsSnapToTickEnabled = p.Step > 0,
            Focusable = false,
        };
        slider.Bind(
            RangeBase.ValueProperty,
            new Binding(nameof(TuningParameter.Value)) { Source = p, Mode = BindingMode.TwoWay }
        );
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(label);
        Grid.SetColumn(value, 1);
        row.Children.Add(value);
        return new StackPanel { Children = { row, slider } };
    }

    private Grid BuildVideoOptions()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,8,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto"),
            RowSpacing = 6,
            Margin = new Thickness(0, 2, 0, 0),
        };

        grid.Children.Add(
            BuildOptionColumn(
                0,
                0,
                nameof(Labels.Resolution),
                nameof(MainWindowViewModel.ResolutionOptions),
                nameof(MainWindowViewModel.SelectedResolution),
                ItemLabel<PresetOption>(o => o.Label, trim: false)
            )
        );

        grid.Children.Add(
            BuildOptionColumn(
                0,
                2,
                nameof(Labels.FrameRate),
                nameof(MainWindowViewModel.FpsOptions),
                nameof(MainWindowViewModel.SelectedFps),
                ItemLabel<IntOption>(o => o.Label, trim: false)
            )
        );

        grid.Children.Add(
            BuildOptionColumn(
                1,
                0,
                nameof(Labels.Bitrate),
                nameof(MainWindowViewModel.BitrateOptions),
                nameof(MainWindowViewModel.SelectedBitrate),
                ItemLabel<IntOption>(o => o.Label, trim: false)
            )
        );

        grid.Children.Add(
            BuildOptionColumn(
                1,
                2,
                nameof(Labels.Codec),
                nameof(MainWindowViewModel.CodecOptions),
                nameof(MainWindowViewModel.SelectedCodec),
                ItemLabel<PresetOption>(o => o.Label, trim: false)
            )
        );

        StackPanel decoderCol = BuildOptionColumn(
            2,
            0,
            nameof(Labels.Decoder),
            nameof(MainWindowViewModel.DecoderOptions),
            nameof(MainWindowViewModel.SelectedDecoder),
            ItemLabel<DecoderOption>(o => o.Label, trim: false)
        );
        Grid.SetColumnSpan(decoderCol, 3);
        grid.Children.Add(decoderCol);

        var hint = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 32,
            Margin = new Thickness(0, 2, 0, 0),
        };
        hint.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(MainWindowViewModel.PriorityHintText))
        );
        hint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        Grid.SetRow(hint, 3);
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
        label.Bind(TextBlock.TextProperty, LabelBinding(labelKey));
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
        title.Bind(TextBlock.TextProperty, LabelBinding(nameof(Labels.Shortcuts)));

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
        credit.Bind(TextBlock.TextProperty, LabelBinding(nameof(Labels.ObamifyCredit)));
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
        card.Bind(BackgroundProperty, this.GetResourceObservable("ThemeBackgroundBrush"));
        card.Bind(BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        card.Bind(CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));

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

    private static Binding LabelBinding(string key) =>
        new($"{nameof(MainWindowViewModel.Labels)}.{key}");

    private TextBlock SectionHeader(string key)
    {
        var text = new TextBlock { FontSize = 13, FontWeight = FontWeight.Bold };
        text.Bind(TextBlock.TextProperty, LabelBinding(key));
        text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        return text;
    }

    private TextBlock InlineLabel(string key)
    {
        var text = new TextBlock { FontSize = 12 };
        text.Bind(TextBlock.TextProperty, LabelBinding(key));
        text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        return text;
    }

    private static Grid BuildToggleRow(string labelKey, string path)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.TextProperty, LabelBinding(labelKey));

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
        line.Bind(BackgroundProperty, this.GetResourceObservable("ThemeSelectionBrush"));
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
        BuildTuningSliders(vm.TuningGroups);
        ApplyPreviewHidden(vm.HidePreview);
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
        if (e.PropertyName == nameof(MainWindowViewModel.HidePreview) && ViewModel is { } current)
            ApplyPreviewHidden(current.HidePreview);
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

    // Offered only while no phone is connected, when pairing is the next thing to do.
    private Button BuildPairButton()
    {
        var pair = SlabButton(LabelBinding(nameof(Labels.PairPhone)), primary: true);
        pair.HorizontalAlignment = HorizontalAlignment.Stretch;
        pair.Bind(
            IsVisibleProperty,
            new Binding("!" + nameof(MainWindowViewModel.Devices) + ".Count")
        );
        pair.Click += OnPairClicked;
        return pair;
    }

    private async void OnPairClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        await new AdbPairingDialog(vm.CreatePairing(), vm.Labels).ShowDialog(this);
        await vm.RefreshDevicesAsync();
    }

    private async void OnChooseTargetClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = vm.Labels.SelectObamifyTargetImage,
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(vm.Labels.ImageFiles)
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

        var dialog = new TargetCropDialog(bitmap, vm.Labels);
        ObamifyTarget? target = await dialog.ShowDialog<ObamifyTarget?>(this);
        if (target is not null)
            vm.SetCustomObamifyTarget(target, file.Name);
    }
}
