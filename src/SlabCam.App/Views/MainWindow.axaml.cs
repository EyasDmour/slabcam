using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using SlabCam.App.ViewModels;
using SlabCam.Effects;

namespace SlabCam.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        CropOverlay.CropChanged += (x, y, w, h) => ViewModel?.SetCrop(x, y, w, h);
        CropOverlay.ResetRequested += () => ViewModel?.ResetCrop();

        DataContextChanged += OnDataContextChanged;
        KeyDown += OnWindowKeyDown;
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    public void SaveScreenshot(string path)
    {
        var pixelSize = new PixelSize(Math.Max(1, (int)Math.Ceiling(Bounds.Width)), Math.Max(1, (int)Math.Ceiling(Bounds.Height)));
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
        if (ViewModel is not { } vm)
            return;

        vm.PreviewFrame += (bgra, dims) => Viewfinder.EnqueueFrame(bgra, dims);
        vm.PreviewCleared += () => Viewfinder.ClearFrame();
        vm.QuitRequested += Close;
    }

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

        if (e.KeySymbol == "?" || (e.Key == Key.OemQuestion && e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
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

    private void OnOneXClicked(object? sender, RoutedEventArgs e) => ViewModel?.SetZoom(1.0);
    private void OnTeleClicked(object? sender, RoutedEventArgs e) => ViewModel?.SetZoom(5.0);
    private void OnLandscapeClicked(object? sender, RoutedEventArgs e) => ViewModel?.SetLandscapeCommand.Execute(false);
    private void OnPortraitClicked(object? sender, RoutedEventArgs e) => ViewModel?.SetLandscapeCommand.Execute(true);
    private void OnHelpBackdropPressed(object? sender, PointerPressedEventArgs e) => ViewModel?.CloseHelpCommand.Execute(null);
    private void OnHelpCardPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;

    private async void OnChooseTargetClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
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
        });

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
