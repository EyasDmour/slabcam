using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SlabCam.Core.Models;

namespace SlabCam.App.Controls;

/// <summary>
/// High-throughput zero-copy preview control rendering BGRA32 camera frames aspect-fitted inside bounds.
/// </summary>
public sealed class ViewfinderControl : Control
{
    public static readonly DirectProperty<ViewfinderControl, Rect> ContentRectProperty =
        AvaloniaProperty.RegisterDirect<ViewfinderControl, Rect>(
            nameof(ContentRect),
            static c => c.ContentRect);

    public static readonly DirectProperty<ViewfinderControl, bool> HasFrameProperty =
        AvaloniaProperty.RegisterDirect<ViewfinderControl, bool>(
            nameof(HasFrame),
            static c => c.HasFrame);

    private readonly object _uploadLock = new();
    private WriteableBitmap? _bitmap;
    private byte[] _stagingBgra = [];
    private FrameDimensions _stagingSize;
    private int _uploadPending;

    private Rect _contentRect;
    private bool _hasFrame;

    public Rect ContentRect
    {
        get => _contentRect;
        private set => SetAndRaise(ContentRectProperty, ref _contentRect, value);
    }

    public bool HasFrame
    {
        get => _hasFrame;
        private set => SetAndRaise(HasFrameProperty, ref _hasFrame, value);
    }

    /// <summary>
    /// Thread-safe: called from the decoder worker thread to stage a BGRA32 frame and coalesce UI repaints.
    /// </summary>
    public void EnqueueFrame(ReadOnlySpan<byte> bgraPixels, FrameDimensions dimensions)
    {
        if (!dimensions.IsValid)
            return;

        int required = dimensions.Width * dimensions.Height * 4;
        if (bgraPixels.Length < required)
            return;

        lock (_uploadLock)
        {
            if (_stagingBgra.Length < required)
                _stagingBgra = new byte[required];
            bgraPixels[..required].CopyTo(_stagingBgra);
            _stagingSize = dimensions;
        }

        if (Interlocked.CompareExchange(ref _uploadPending, 1, 0) == 0)
            Dispatcher.UIThread.Post(FlushStagedFrame, DispatcherPriority.Render);
    }

    public void ClearFrame()
    {
        lock (_uploadLock)
        {
            _stagingSize = default;
        }

        void ResetOnUi()
        {
            _bitmap?.Dispose();
            _bitmap = null;
            HasFrame = false;
            ContentRect = default;
            InvalidateVisual();
        }

        if (Dispatcher.UIThread.CheckAccess())
            ResetOnUi();
        else
            Dispatcher.UIThread.Post(ResetOnUi, DispatcherPriority.Render);
    }

    public override void Render(DrawingContext context)
    {
        if (_bitmap is null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        Rect dst = ComputeContentRect(Bounds.Size, _bitmap.PixelSize);
        if (dst != ContentRect)
            ContentRect = dst;

        context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), dst);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_bitmap is not null)
            ContentRect = ComputeContentRect(e.NewSize, _bitmap.PixelSize);
    }

    private void FlushStagedFrame()
    {
        Interlocked.Exchange(ref _uploadPending, 0);

        FrameDimensions dims;
        lock (_uploadLock)
        {
            dims = _stagingSize;
            if (!dims.IsValid)
                return;

            if (_bitmap is null || _bitmap.PixelSize.Width != dims.Width || _bitmap.PixelSize.Height != dims.Height)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(
                    new PixelSize(dims.Width, dims.Height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Opaque);
            }

            using ILockedFramebuffer fb = _bitmap.Lock();
            int rowBytes = dims.Width * 4;
            for (int y = 0; y < dims.Height; y++)
            {
                Marshal.Copy(_stagingBgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
            }
        }

        HasFrame = true;
        ContentRect = ComputeContentRect(Bounds.Size, _bitmap.PixelSize);
        InvalidateVisual();
    }

    private static Rect ComputeContentRect(Size bounds, PixelSize frameSize)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || frameSize.Width <= 0 || frameSize.Height <= 0)
            return default;

        double scale = Math.Min(bounds.Width / frameSize.Width, bounds.Height / frameSize.Height);
        double w = frameSize.Width * scale;
        double h = frameSize.Height * scale;
        return new Rect((bounds.Width - w) * 0.5, (bounds.Height - h) * 0.5, w, h);
    }
}
