using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using SlabCam.App.Services;
using SlabCam.Effects;

namespace SlabCam.App.Views;

public sealed partial class TargetCropDialog : Window
{
    private readonly Bitmap? _sourceBitmap;
    private readonly int _targetSize;

    public TargetCropDialog()
        : this(null, new LocalizationService("en"), 128)
    {
    }

    public TargetCropDialog(Bitmap? sourceBitmap, LocalizationService loc, int targetSize = 128)
    {
        _sourceBitmap = sourceBitmap;
        _targetSize = targetSize;
        DataContext = loc;
        InitializeComponent();

        if (_sourceBitmap is not null)
            CropControl.SourceBitmap = _sourceBitmap;

        KeyDown += OnDialogKeyDown;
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

    private void OnResetClicked(object? sender, RoutedEventArgs e) => CropControl.ResetCrop();

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirmClicked(object? sender, RoutedEventArgs e) => Confirm();

    private void Confirm()
    {
        if (_sourceBitmap is null)
        {
            Close(null);
            return;
        }

        ObamifyTarget target = TargetImageProcessor.BuildTarget(_sourceBitmap, CropControl.CropRectPx, _targetSize);
        Close(target);
    }
}
