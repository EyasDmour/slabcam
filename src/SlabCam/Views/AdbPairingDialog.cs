using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QRCoder;
using SlabCam.Models;
using SlabCam.ViewModels;

namespace SlabCam.Views;

/// <summary>Walks the user through pairing a phone for wireless debugging.</summary>
public sealed class AdbPairingDialog : Window
{
    private readonly AdbPairingViewModel _pairing;
    private readonly CancellationTokenSource _closing = new();

    // The code is drawn with hard pixel edges, so it stays sharp at any display scale.
    private readonly Image _qr = new()
    {
        Width = 220,
        Height = 220,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    public AdbPairingDialog(AdbPairingViewModel pairing, Labels labels)
    {
        _pairing = pairing;
        DataContext = pairing;
        Title = labels.PairPhoneTitle;
        Icon = AppIcon.Load();
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Bind(BackgroundProperty, this.GetResourceObservable("ThemeBackgroundBrush"));
        Bind(ForegroundProperty, this.GetResourceObservable("ThemeForegroundBrush"));
        RenderOptions.SetBitmapInterpolationMode(_qr, BitmapInterpolationMode.None);

        Content = BuildContent(labels);
        ShowQr();
        pairing.PropertyChanged += OnPairingChanged;
        pairing.Paired += Close;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await _pairing.RunAsync(_closing.Token);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing.Cancel();
        _pairing.PropertyChanged -= OnPairingChanged;
        _pairing.Paired -= Close;
        (_qr.Source as IDisposable)?.Dispose();
        base.OnClosed(e);
    }

    private void OnPairingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AdbPairingViewModel.Code))
            ShowQr();
    }

    private void ShowQr()
    {
        using QRCodeData data = QRCodeGenerator.GenerateQrCode(
            _pairing.Code.QrText,
            QRCodeGenerator.ECCLevel.M
        );
        using var png = new MemoryStream(new PngByteQRCode(data).GetGraphic(8));
        (_qr.Source as IDisposable)?.Dispose();
        _qr.Source = new Bitmap(png);
    }

    private StackPanel BuildContent(Labels labels)
    {
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        panel.Children.Add(
            new TextBlock
            {
                Text = labels.PairPhoneTitle,
                FontSize = 16,
                FontWeight = FontWeight.Bold,
            }
        );
        panel.Children.Add(Text(labels.PairStepWirelessDebugging));
        panel.Children.Add(Text(labels.PairStepSameNetwork));
        panel.Children.Add(Text(labels.PairStepScan));
        panel.Children.Add(_qr);

        var status = Text(null);
        status.TextAlignment = TextAlignment.Center;
        status.Bind(TextBlock.TextProperty, new Binding(nameof(AdbPairingViewModel.Status)));
        status.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeAccentBrush"));
        panel.Children.Add(status);

        var divider = new Border { Height = 1, Margin = new Thickness(0, 4) };
        divider.Bind(Border.BackgroundProperty, this.GetResourceObservable("ThemeSelectionBrush"));
        panel.Children.Add(divider);

        panel.Children.Add(Text(labels.PairWithCodeHint));
        panel.Children.Add(BuildCodeRow(labels));

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,Auto") };
        var usb = Text(labels.PairUsbHint);
        usb.VerticalAlignment = VerticalAlignment.Center;
        usb.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("ThemeMutedBrush"));
        footer.Children.Add(usb);
        var close = SlabButton(labels.Close);
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 2);
        footer.Children.Add(close);
        panel.Children.Add(footer);
        return panel;
    }

    private static Grid BuildCodeRow(Labels labels)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,120,8,Auto") };
        var address = new TextBox { PlaceholderText = labels.PairingAddress };
        address.Bind(
            TextBox.TextProperty,
            new Binding(nameof(AdbPairingViewModel.Address)) { Mode = BindingMode.TwoWay }
        );
        row.Children.Add(address);

        var code = new TextBox { PlaceholderText = labels.PairingCode };
        code.Bind(
            TextBox.TextProperty,
            new Binding(nameof(AdbPairingViewModel.PairingCode)) { Mode = BindingMode.TwoWay }
        );
        Grid.SetColumn(code, 2);
        row.Children.Add(code);

        var pair = SlabButton(labels.Pair, primary: true);
        pair.Bind(
            Button.CommandProperty,
            new Binding(nameof(AdbPairingViewModel.PairWithCodeCommand))
        );
        Grid.SetColumn(pair, 4);
        row.Children.Add(pair);
        return row;
    }

    private static TextBlock Text(string? text) =>
        new()
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

    private static Button SlabButton(string content, bool primary = false)
    {
        var button = new Button
        {
            Content = content,
            Focusable = false,
            Classes = { "slab" },
        };
        if (primary)
            button.Classes.Add("primary");
        return button;
    }
}
