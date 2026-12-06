using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SlabCam.Controls;
using SlabCam.Effects;
using SlabCam.Services;

namespace SlabCam.Views;

public sealed class TargetCropDialog : Window
{
    private readonly Bitmap? _sourceBitmap;
    private readonly int _targetSize;
    private readonly SquareCropControl _cropControl;

    public TargetCropDialog()
        : this(null, new LocalizationService("en"), 128) { }

    public TargetCropDialog(Bitmap? sourceBitmap, LocalizationService loc, int targetSize = 128)
    {
        _sourceBitmap = sourceBitmap;
        _targetSize = targetSize;

        // The whole dialog binds against the LocalizationService, exactly as x:DataType did.
        DataContext = loc;
        this.Bind(TitleProperty, new Binding(nameof(LocalizationService.CropTargetTitle)));
        Icon = AppIcon.Load();
        Width = 560;
        Height = 560;
        MinWidth = 420;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this.Bind(BackgroundProperty, this.GetResourceObservable("ThemeBackgroundBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ThemeForegroundBrush"));

        _cropControl = new SquareCropControl();
        _cropControl.Bind(
            SquareCropControl.AccentBrushProperty,
            this.GetResourceObservable("ThemeAccentBrush")
        );
        _cropControl.Bind(
            SquareCropControl.AccentForegroundBrushProperty,
            this.GetResourceObservable("ThemeAccentForegroundBrush")
        );

        if (_sourceBitmap is not null)
            _cropControl.SourceBitmap = _sourceBitmap;

        Content = BuildContent(loc);

        KeyDown += OnDialogKeyDown;
    }

    private Grid BuildContent(LocalizationService loc)
    {
        var title = new TextBlock { FontSize = 16, FontWeight = FontWeight.Bold };
        title.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(LocalizationService.CropTargetTitle))
        );

        var hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        hint.Bind(TextBlock.TextProperty, new Binding(nameof(LocalizationService.CropTargetHint)));
        hint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));

        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(title);
        header.Children.Add(hint);

        var frame = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#09090b")),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = _cropControl,
        };
        frame.Bind(Border.BorderBrushProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        frame.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("ThemeCornerRadius"));

        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
        };
        buttons.Children.Add(
            SlabButton(nameof(LocalizationService.Reset), OnResetClicked, column: 0)
        );
        buttons.Children.Add(
            SlabButton(nameof(LocalizationService.Cancel), OnCancelClicked, column: 2)
        );
        buttons.Children.Add(
            SlabButton(
                nameof(LocalizationService.UseTarget),
                OnConfirmClicked,
                column: 3,
                primary: true
            )
        );

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12,
            Margin = new Thickness(16),
        };
        Grid.SetRow(header, 0);
        Grid.SetRow(frame, 1);
        Grid.SetRow(buttons, 2);
        root.Children.Add(header);
        root.Children.Add(frame);
        root.Children.Add(buttons);
        return root;
    }

    private static Button SlabButton(
        string contentKey,
        EventHandler<RoutedEventArgs> onClick,
        int column,
        bool primary = false
    )
    {
        var button = new Button { Focusable = false, Classes = { "slab" } };
        if (primary)
            button.Classes.Add("primary");

        button.Bind(ContentControl.ContentProperty, new Binding(contentKey));
        button.Click += onClick;
        Grid.SetColumn(button, column);
        return button;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _sourceBitmap?.Dispose();
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Confirm();
            e.Handled = true;
        }
    }

    private void OnResetClicked(object? sender, RoutedEventArgs e) => _cropControl.ResetCrop();

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirmClicked(object? sender, RoutedEventArgs e) => Confirm();

    private void Confirm()
    {
        if (_sourceBitmap is null)
        {
            Close(null);
            return;
        }

        ObamifyTarget target = TargetImageProcessor.BuildTarget(
            _sourceBitmap,
            _cropControl.CropRectPx,
            _targetSize
        );
        Close(target);
    }
}
