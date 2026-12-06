using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SlabCam.Services;

namespace SlabCam.Controls;

/// <summary>
/// Interactive 1:1 square crop selector for choosing an Obamify target region.
/// Supports panning, corner resizing, scroll-wheel zoom, and double-click reset.
/// </summary>
public sealed class SquareCropControl : Control
{
    private enum DragMode
    {
        None,
        Pan,
        HandleTopLeft,
        HandleTopRight,
        HandleBottomLeft,
        HandleBottomRight,
    }

    public static readonly StyledProperty<Bitmap?> SourceBitmapProperty = AvaloniaProperty.Register<
        SquareCropControl,
        Bitmap?
    >(nameof(SourceBitmap));

    public static readonly StyledProperty<Rect> CropRectPxProperty = AvaloniaProperty.Register<
        SquareCropControl,
        Rect
    >(nameof(CropRectPx));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty = AvaloniaProperty.Register<
        SquareCropControl,
        IBrush?
    >(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> AccentForegroundBrushProperty =
        AvaloniaProperty.Register<SquareCropControl, IBrush?>(nameof(AccentForegroundBrush));

    static SquareCropControl()
    {
        AffectsRender<SquareCropControl>(
            SourceBitmapProperty,
            CropRectPxProperty,
            AccentBrushProperty,
            AccentForegroundBrushProperty
        );
        SourceBitmapProperty.Changed.AddClassHandler<SquareCropControl>((c, _) => c.ResetCrop());
    }

    private DragMode _mode;
    private Point _pressPos;
    private Rect _startCrop;
    private DateTime _lastClickUtc;

    public Bitmap? SourceBitmap
    {
        get => GetValue(SourceBitmapProperty);
        set => SetValue(SourceBitmapProperty, value);
    }

    public Rect CropRectPx
    {
        get => GetValue(CropRectPxProperty);
        set => SetValue(CropRectPxProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public IBrush? AccentForegroundBrush
    {
        get => GetValue(AccentForegroundBrushProperty);
        set => SetValue(AccentForegroundBrushProperty, value);
    }

    public void ResetCrop()
    {
        if (SourceBitmap is { } bmp)
            CropRectPx = TargetImageProcessor.ComputeInitialSquareCrop(
                bmp.PixelSize.Width,
                bmp.PixelSize.Height
            );
        else
            CropRectPx = default;
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(9, 9, 11)), new Rect(Bounds.Size));

        if (SourceBitmap is not { } bmp)
            return;

        Rect imgRect = GetImageDestRect(bmp);
        if (imgRect.Width <= 4 || imgRect.Height <= 4)
            return;

        context.DrawImage(bmp, new Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height), imgRect);

        double scale = imgRect.Width / bmp.PixelSize.Width;
        Rect cropPx = TargetImageProcessor.ClampSquareCrop(
            CropRectPx,
            bmp.PixelSize.Width,
            bmp.PixelSize.Height
        );
        var box = new Rect(
            imgRect.X + cropPx.X * scale,
            imgRect.Y + cropPx.Y * scale,
            cropPx.Width * scale,
            cropPx.Height * scale
        );

        IBrush scrim = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0));
        if (box.Y > imgRect.Y)
            context.FillRectangle(
                scrim,
                new Rect(imgRect.X, imgRect.Y, imgRect.Width, box.Y - imgRect.Y)
            );
        if (box.Bottom < imgRect.Bottom)
            context.FillRectangle(
                scrim,
                new Rect(imgRect.X, box.Bottom, imgRect.Width, imgRect.Bottom - box.Bottom)
            );
        if (box.X > imgRect.X)
            context.FillRectangle(scrim, new Rect(imgRect.X, box.Y, box.X - imgRect.X, box.Height));
        if (box.Right < imgRect.Right)
            context.FillRectangle(
                scrim,
                new Rect(box.Right, box.Y, imgRect.Right - box.Right, box.Height)
            );

        var guidePen = new Pen(new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)), 1);
        for (int i = 1; i <= 2; i++)
        {
            double gx = box.X + box.Width * i / 3.0;
            double gy = box.Y + box.Height * i / 3.0;
            context.DrawLine(guidePen, new Point(gx, box.Y), new Point(gx, box.Bottom));
            context.DrawLine(guidePen, new Point(box.X, gy), new Point(box.Right, gy));
        }

        IBrush accent = AccentBrush ?? Brushes.Gold;
        IBrush accentFg = AccentForegroundBrush ?? Brushes.Black;
        context.DrawRectangle(null, new Pen(accent, 2.0), box);

        var handlePen = new Pen(accentFg, 1.0);
        Span<Point> corners = [box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight];
        foreach (Point corner in corners)
            context.DrawRectangle(
                accent,
                handlePen,
                new Rect(corner.X - 5, corner.Y - 5, 10, 10),
                2,
                2
            );
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (SourceBitmap is not { } bmp || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        Rect imgRect = GetImageDestRect(bmp);
        if (imgRect.Width <= 4 || imgRect.Height <= 4)
            return;

        Point pt = e.GetPosition(this);
        DateTime now = DateTime.UtcNow;
        if ((now - _lastClickUtc).TotalMilliseconds < 320)
        {
            _lastClickUtc = DateTime.MinValue;
            _mode = DragMode.None;
            ResetCrop();
            e.Handled = true;
            return;
        }
        _lastClickUtc = now;

        _pressPos = pt;
        _startCrop = TargetImageProcessor.ClampSquareCrop(
            CropRectPx,
            bmp.PixelSize.Width,
            bmp.PixelSize.Height
        );
        _mode = HitTestMode(pt, imgRect, bmp);

        if (_mode != DragMode.None)
        {
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (SourceBitmap is not { } bmp)
            return;

        Rect imgRect = GetImageDestRect(bmp);
        if (imgRect.Width <= 4 || imgRect.Height <= 4)
            return;

        Point pt = e.GetPosition(this);
        if (_mode == DragMode.None)
        {
            Cursor = HitTestMode(pt, imgRect, bmp) switch
            {
                DragMode.HandleTopLeft or DragMode.HandleBottomRight => new Cursor(
                    StandardCursorType.TopLeftCorner
                ),
                DragMode.HandleTopRight or DragMode.HandleBottomLeft => new Cursor(
                    StandardCursorType.TopRightCorner
                ),
                DragMode.Pan => new Cursor(StandardCursorType.SizeAll),
                _ => Cursor.Default,
            };
            return;
        }

        double scale = imgRect.Width / bmp.PixelSize.Width;
        double dx = (pt.X - _pressPos.X) / scale;
        double dy = (pt.Y - _pressPos.Y) / scale;
        int pw = bmp.PixelSize.Width;
        int ph = bmp.PixelSize.Height;

        if (_mode == DragMode.Pan)
        {
            CropRectPx = TargetImageProcessor.ClampSquareCrop(
                new Rect(_startCrop.X + dx, _startCrop.Y + dy, _startCrop.Width, _startCrop.Height),
                pw,
                ph
            );
            return;
        }

        double minSide = Math.Min(16.0, Math.Min(pw, ph));
        double nl = _startCrop.X;
        double nt = _startCrop.Y;
        double nr = _startCrop.Right;
        double nb = _startCrop.Bottom;

        switch (_mode)
        {
            case DragMode.HandleTopLeft:
            {
                double maxSide = Math.Min(nr, nb);
                double candL = Math.Clamp(nl + dx, 0.0, nr - minSide);
                double candT = Math.Clamp(nt + dy, 0.0, nb - minSide);
                double side = Math.Clamp(Math.Min(nr - candL, nb - candT), minSide, maxSide);
                nl = nr - side;
                nt = nb - side;
                break;
            }
            case DragMode.HandleTopRight:
            {
                double maxSide = Math.Min(pw - nl, nb);
                double candR = Math.Clamp(nr + dx, nl + minSide, pw);
                double candT = Math.Clamp(nt + dy, 0.0, nb - minSide);
                double side = Math.Clamp(Math.Min(candR - nl, nb - candT), minSide, maxSide);
                nr = nl + side;
                nt = nb - side;
                break;
            }
            case DragMode.HandleBottomLeft:
            {
                double maxSide = Math.Min(nr, ph - nt);
                double candL = Math.Clamp(nl + dx, 0.0, nr - minSide);
                double candB = Math.Clamp(nb + dy, nt + minSide, ph);
                double side = Math.Clamp(Math.Min(nr - candL, candB - nt), minSide, maxSide);
                nl = nr - side;
                nb = nt + side;
                break;
            }
            case DragMode.HandleBottomRight:
            {
                double maxSide = Math.Min(pw - nl, ph - nt);
                double candR = Math.Clamp(nr + dx, nl + minSide, pw);
                double candB = Math.Clamp(nb + dy, nt + minSide, ph);
                double side = Math.Clamp(Math.Min(candR - nl, candB - nt), minSide, maxSide);
                nr = nl + side;
                nb = nt + side;
                break;
            }
        }

        CropRectPx = new Rect(nl, nt, nr - nl, nb - nt);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (ReferenceEquals(e.Pointer.Captured, this))
            e.Pointer.Capture(null);
        _mode = DragMode.None;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _mode = DragMode.None;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (SourceBitmap is not { } bmp || Math.Abs(e.Delta.Y) < 1e-6)
            return;

        int pw = bmp.PixelSize.Width;
        int ph = bmp.PixelSize.Height;
        Rect cur = TargetImageProcessor.ClampSquareCrop(CropRectPx, pw, ph);
        double factor = e.Delta.Y > 0 ? 0.88 : 1.12;
        double maxSide = Math.Min(pw, ph);
        double minSide = Math.Min(16.0, maxSide);
        double newSide = Math.Clamp(cur.Width * factor, minSide, maxSide);
        double cx = cur.X + cur.Width * 0.5;
        double cy = cur.Y + cur.Height * 0.5;
        CropRectPx = TargetImageProcessor.ClampSquareCrop(
            new Rect(cx - newSide * 0.5, cy - newSide * 0.5, newSide, newSide),
            pw,
            ph
        );
        e.Handled = true;
    }

    private Rect GetImageDestRect(Bitmap bmp)
    {
        const double pad = 12.0;
        double availW = Math.Max(0.0, Bounds.Width - pad * 2.0);
        double availH = Math.Max(0.0, Bounds.Height - pad * 2.0);
        if (availW <= 1 || availH <= 1 || bmp.PixelSize.Width <= 0 || bmp.PixelSize.Height <= 0)
            return default;

        double scale = Math.Min(availW / bmp.PixelSize.Width, availH / bmp.PixelSize.Height);
        double w = bmp.PixelSize.Width * scale;
        double h = bmp.PixelSize.Height * scale;
        return new Rect((Bounds.Width - w) * 0.5, (Bounds.Height - h) * 0.5, w, h);
    }

    private DragMode HitTestMode(Point pt, Rect imgRect, Bitmap bmp)
    {
        double scale = imgRect.Width / bmp.PixelSize.Width;
        Rect cropPx = TargetImageProcessor.ClampSquareCrop(
            CropRectPx,
            bmp.PixelSize.Width,
            bmp.PixelSize.Height
        );
        var box = new Rect(
            imgRect.X + cropPx.X * scale,
            imgRect.Y + cropPx.Y * scale,
            cropPx.Width * scale,
            cropPx.Height * scale
        );

        const double hitRadius = 14.0;
        if (IsNear(pt, box.TopLeft, hitRadius))
            return DragMode.HandleTopLeft;
        if (IsNear(pt, box.TopRight, hitRadius))
            return DragMode.HandleTopRight;
        if (IsNear(pt, box.BottomLeft, hitRadius))
            return DragMode.HandleBottomLeft;
        if (IsNear(pt, box.BottomRight, hitRadius))
            return DragMode.HandleBottomRight;
        if (box.Contains(pt))
            return DragMode.Pan;
        return DragMode.None;
    }

    private static bool IsNear(Point a, Point b, double r) =>
        Math.Abs(a.X - b.X) <= r && Math.Abs(a.Y - b.Y) <= r;
}
