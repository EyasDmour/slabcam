using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using SlabCam.Models;

namespace SlabCam.Controls;

/// <summary>
/// Interactive visual crop overlay matching ContentRect: drag from full-frame to draw a crop,
/// pan the box, resize corners (with optional aspect lock), or double-click to reset.
/// </summary>
public sealed class CropOverlayControl : Control
{
    private enum DragMode
    {
        None,
        DrawNew,
        Pan,
        HandleTopLeft,
        HandleTopRight,
        HandleBottomLeft,
        HandleBottomRight,
    }

    public static readonly StyledProperty<Rect> ContentRectProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        Rect
    >(nameof(ContentRect));

    public static readonly StyledProperty<double> CropXProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        double
    >(nameof(CropX));

    public static readonly StyledProperty<double> CropYProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        double
    >(nameof(CropY));

    public static readonly StyledProperty<double> CropWProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        double
    >(nameof(CropW), 1.0);

    public static readonly StyledProperty<double> CropHProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        double
    >(nameof(CropH), 1.0);

    public static readonly StyledProperty<bool> CropActiveProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        bool
    >(nameof(CropActive));

    public static readonly StyledProperty<bool> LockAspectProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        bool
    >(nameof(LockAspect), true);

    public static readonly StyledProperty<IBrush?> AccentBrushProperty = AvaloniaProperty.Register<
        CropOverlayControl,
        IBrush?
    >(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> AccentForegroundBrushProperty =
        AvaloniaProperty.Register<CropOverlayControl, IBrush?>(nameof(AccentForegroundBrush));

    static CropOverlayControl()
    {
        AffectsRender<CropOverlayControl>(
            ContentRectProperty,
            CropXProperty,
            CropYProperty,
            CropWProperty,
            CropHProperty,
            CropActiveProperty,
            AccentBrushProperty,
            AccentForegroundBrushProperty
        );
    }

    private static readonly IBrush ScrimBrush = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0));
    private static readonly Pen GuidePen = new(
        new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
        1
    );
    private static readonly Pen IdleBorderPen = new(
        new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
        1.0
    );
    private static readonly Cursor TopLeftCursor = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor TopRightCursor = new(StandardCursorType.TopRightCorner);
    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);

    private IBrush? _cachedAccentBrush;
    private Pen? _accentBorderPen;
    private IBrush? _cachedAccentFgBrush;
    private Pen? _handlePen;

    private DragMode _mode;
    private Point _pressPos;
    private bool _moved;
    private double _anchorX;
    private double _anchorY;
    private double _startLeft;
    private double _startTop;
    private double _startRight;
    private double _startBottom;
    private DateTime _lastClickUtc;

    public event Action<double, double, double, double>? CropChanged;
    public event Action? ResetRequested;

    public Rect ContentRect
    {
        get => GetValue(ContentRectProperty);
        set => SetValue(ContentRectProperty, value);
    }

    public double CropX
    {
        get => GetValue(CropXProperty);
        set => SetValue(CropXProperty, value);
    }

    public double CropY
    {
        get => GetValue(CropYProperty);
        set => SetValue(CropYProperty, value);
    }

    public double CropW
    {
        get => GetValue(CropWProperty);
        set => SetValue(CropWProperty, value);
    }

    public double CropH
    {
        get => GetValue(CropHProperty);
        set => SetValue(CropHProperty, value);
    }

    public bool CropActive
    {
        get => GetValue(CropActiveProperty);
        set => SetValue(CropActiveProperty, value);
    }

    public bool LockAspect
    {
        get => GetValue(LockAspectProperty);
        set => SetValue(LockAspectProperty, value);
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

    public override void Render(DrawingContext context)
    {
        Rect cr = ContentRect;
        if (cr.Width <= 8 || cr.Height <= 8)
            return;

        // Invisible hit-test target over the active image area.
        context.FillRectangle(Brushes.Transparent, cr);

        double bx = cr.X + CropX * cr.Width;
        double by = cr.Y + CropY * cr.Height;
        double bw = CropW * cr.Width;
        double bh = CropH * cr.Height;
        var box = new Rect(bx, by, bw, bh);

        bool showMask =
            CropActive || (_mode != DragMode.None && (_mode != DragMode.DrawNew || _moved));
        IBrush accent = AccentBrush ?? Brushes.Gold;
        IBrush accentFg = AccentForegroundBrush ?? Brushes.Black;

        if (showMask)
        {
            if (by > cr.Y)
                context.FillRectangle(ScrimBrush, new Rect(cr.X, cr.Y, cr.Width, by - cr.Y));
            if (box.Bottom < cr.Bottom)
                context.FillRectangle(
                    ScrimBrush,
                    new Rect(cr.X, box.Bottom, cr.Width, cr.Bottom - box.Bottom)
                );
            if (bx > cr.X)
                context.FillRectangle(ScrimBrush, new Rect(cr.X, by, bx - cr.X, bh));
            if (box.Right < cr.Right)
                context.FillRectangle(
                    ScrimBrush,
                    new Rect(box.Right, by, cr.Right - box.Right, bh)
                );

            // Rule-of-thirds guides
            for (int i = 1; i <= 2; i++)
            {
                double gx = bx + bw * i / 3.0;
                double gy = by + bh * i / 3.0;
                context.DrawLine(GuidePen, new Point(gx, by), new Point(gx, box.Bottom));
                context.DrawLine(GuidePen, new Point(bx, gy), new Point(box.Right, gy));
            }
        }

        if (showMask)
        {
            if (!ReferenceEquals(_cachedAccentBrush, accent) || _accentBorderPen is null)
            {
                _cachedAccentBrush = accent;
                _accentBorderPen = new Pen(accent, 2.0);
            }

            if (!ReferenceEquals(_cachedAccentFgBrush, accentFg) || _handlePen is null)
            {
                _cachedAccentFgBrush = accentFg;
                _handlePen = new Pen(accentFg, 1.0);
            }

            context.DrawRectangle(null, _accentBorderPen, box);

            Span<Point> corners = [box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight];
            foreach (Point corner in corners)
            {
                var r = new Rect(corner.X - 5, corner.Y - 5, 10, 10);
                context.DrawRectangle(accent, _handlePen, r, 2, 2);
            }
        }
        else
        {
            context.DrawRectangle(null, IdleBorderPen, box);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        Rect cr = ContentRect;
        if (cr.Width <= 8 || cr.Height <= 8)
            return;

        Point pt = e.GetPosition(this);
        if (!cr.Contains(pt))
            return;

        DateTime now = DateTime.UtcNow;
        if ((now - _lastClickUtc).TotalMilliseconds < 320)
        {
            _lastClickUtc = DateTime.MinValue;
            _mode = DragMode.None;
            ResetRequested?.Invoke();
            e.Handled = true;
            return;
        }
        _lastClickUtc = now;

        _pressPos = pt;
        _moved = false;
        _mode = HitTestMode(pt, cr);
        _anchorX = Math.Clamp((pt.X - cr.X) / cr.Width, 0.0, 1.0);
        _anchorY = Math.Clamp((pt.Y - cr.Y) / cr.Height, 0.0, 1.0);
        _startLeft = CropX;
        _startTop = CropY;
        _startRight = CropX + CropW;
        _startBottom = CropY + CropH;

        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Rect cr = ContentRect;
        if (cr.Width <= 8 || cr.Height <= 8)
            return;

        Point pt = e.GetPosition(this);
        if (_mode == DragMode.None)
        {
            Cursor nextCursor = HitTestMode(pt, cr) switch
            {
                DragMode.HandleTopLeft or DragMode.HandleBottomRight => TopLeftCursor,
                DragMode.HandleTopRight or DragMode.HandleBottomLeft => TopRightCursor,
                DragMode.Pan => PanCursor,
                _ => CrossCursor,
            };
            if (!ReferenceEquals(Cursor, nextCursor))
                Cursor = nextCursor;
            return;
        }

        if (_mode == DragMode.DrawNew)
        {
            if (!_moved && Math.Abs(pt.X - _pressPos.X) <= 6 && Math.Abs(pt.Y - _pressPos.Y) <= 6)
                return;
            _moved = true;

            double cx = Math.Clamp((pt.X - cr.X) / cr.Width, 0.0, 1.0);
            double cy = Math.Clamp((pt.Y - cr.Y) / cr.Height, 0.0, 1.0);
            const double minS = CropRect.MinSize;

            if (LockAspect)
            {
                double side = Math.Max(
                    minS,
                    Math.Max(Math.Abs(cx - _anchorX), Math.Abs(cy - _anchorY))
                );
                double maxSide = Math.Min(
                    cx >= _anchorX ? (1.0 - _anchorX) : _anchorX,
                    cy >= _anchorY ? (1.0 - _anchorY) : _anchorY
                );
                side = Math.Clamp(side, minS, Math.Max(minS, maxSide));
                double l = Math.Clamp(
                    cx >= _anchorX ? _anchorX : (_anchorX - side),
                    0.0,
                    1.0 - side
                );
                double t = Math.Clamp(
                    cy >= _anchorY ? _anchorY : (_anchorY - side),
                    0.0,
                    1.0 - side
                );
                CropChanged?.Invoke(l, t, side, side);
            }
            else
            {
                double l = Math.Min(_anchorX, cx);
                double t = Math.Min(_anchorY, cy);
                double w = Math.Max(minS, Math.Abs(cx - _anchorX));
                double h = Math.Max(minS, Math.Abs(cy - _anchorY));
                l = Math.Clamp(l, 0.0, 1.0 - w);
                t = Math.Clamp(t, 0.0, 1.0 - h);
                CropChanged?.Invoke(l, t, w, h);
            }
            InvalidateVisual();
            return;
        }

        double dx = (pt.X - _pressPos.X) / cr.Width;
        double dy = (pt.Y - _pressPos.Y) / cr.Height;

        if (_mode == DragMode.Pan)
        {
            double w = _startRight - _startLeft;
            double h = _startBottom - _startTop;
            double nx = Math.Clamp(_startLeft + dx, 0.0, 1.0 - w);
            double ny = Math.Clamp(_startTop + dy, 0.0, 1.0 - h);
            CropChanged?.Invoke(nx, ny, w, h);
            InvalidateVisual();
            return;
        }

        const double minSize = CropRect.MinSize;
        double nl = _startLeft;
        double nt = _startTop;
        double nr = _startRight;
        double nb = _startBottom;

        switch (_mode)
        {
            case DragMode.HandleTopLeft:
                nl = Math.Clamp(_startLeft + dx, 0.0, _startRight - minSize);
                nt = Math.Clamp(_startTop + dy, 0.0, _startBottom - minSize);
                if (LockAspect)
                {
                    double s = Math.Max(minSize, Math.Min(_startRight - nl, _startBottom - nt));
                    nl = _startRight - s;
                    nt = _startBottom - s;
                }
                break;

            case DragMode.HandleTopRight:
                nr = Math.Clamp(_startRight + dx, _startLeft + minSize, 1.0);
                nt = Math.Clamp(_startTop + dy, 0.0, _startBottom - minSize);
                if (LockAspect)
                {
                    double s = Math.Max(minSize, Math.Min(nr - _startLeft, _startBottom - nt));
                    nr = _startLeft + s;
                    nt = _startBottom - s;
                }
                break;

            case DragMode.HandleBottomLeft:
                nl = Math.Clamp(_startLeft + dx, 0.0, _startRight - minSize);
                nb = Math.Clamp(_startBottom + dy, _startTop + minSize, 1.0);
                if (LockAspect)
                {
                    double s = Math.Max(minSize, Math.Min(_startRight - nl, nb - _startTop));
                    nl = _startRight - s;
                    nb = _startTop + s;
                }
                break;

            case DragMode.HandleBottomRight:
                nr = Math.Clamp(_startRight + dx, _startLeft + minSize, 1.0);
                nb = Math.Clamp(_startBottom + dy, _startTop + minSize, 1.0);
                if (LockAspect)
                {
                    double s = Math.Max(minSize, Math.Min(nr - _startLeft, nb - _startTop));
                    nr = _startLeft + s;
                    nb = _startTop + s;
                }
                break;
        }

        CropChanged?.Invoke(nl, nt, nr - nl, nb - nt);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FinishDrag(e.Pointer);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _mode = DragMode.None;
        _moved = false;
        InvalidateVisual();
    }

    private void FinishDrag(IPointer pointer)
    {
        if (ReferenceEquals(pointer.Captured, this))
            pointer.Capture(null);
        _mode = DragMode.None;
        _moved = false;
        InvalidateVisual();
    }

    private DragMode HitTestMode(Point pt, Rect cr)
    {
        if (!CropActive)
            return DragMode.DrawNew;

        var box = new Rect(
            cr.X + CropX * cr.Width,
            cr.Y + CropY * cr.Height,
            CropW * cr.Width,
            CropH * cr.Height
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

        if (box.Inflate(-8).Contains(pt))
            return DragMode.Pan;

        return DragMode.DrawNew;
    }

    private static bool IsNear(Point a, Point b, double r) =>
        Math.Abs(a.X - b.X) <= r && Math.Abs(a.Y - b.Y) <= r;
}
