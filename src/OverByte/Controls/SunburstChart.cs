using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverByte.Core;

namespace OverByte.Controls;

/// <summary>
/// Interactive sunburst. The UI thread does almost nothing heavy:
///   1. layout is built in parallel (<see cref="SunburstLayout.Build"/>),
///   2. pixels are rasterised in parallel (<see cref="SunburstRasterizer"/>),
///   3. the frozen bitmap is handed to the UI thread, which only blits it and
///      draws a handful of labels plus the hover outline.
/// Renders are cancellable and versioned, so resizing / navigating never queues
/// stale work.
/// </summary>
public sealed class SunburstChart : FrameworkElement
{
    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _baseLayer = new();
    private readonly DrawingVisual _hoverLayer = new();

    private FileNode? _center;
    private ColorMode _colorMode = ColorMode.ByFolder;
    private int _maxDepth = 7;

    private SunburstLayout? _layout;
    private BitmapSource? _bitmap;
    private CancellationTokenSource? _renderCts;
    private int _version;

    private FileNode? _hovered;
    private bool _hoverCenter;
    private FileNode? _highlight;

    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface TitleFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush CenterFill = Frozen(new SolidColorBrush(Color.FromRgb(0x22, 0x26, 0x2E)));
    private static readonly Brush CenterHoverFill = Frozen(new SolidColorBrush(Color.FromRgb(0x2C, 0x31, 0x3B)));
    private static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEC)));
    private static readonly Brush DimTextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x9A, 0xA1, 0xAD)));
    private static readonly Brush DarkLabel = Frozen(new SolidColorBrush(Color.FromArgb(0xE0, 0x10, 0x12, 0x16)));
    private static readonly Brush LightLabel = Frozen(new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush HoverFill = Frozen(new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)));
    private static readonly Pen HoverPen = Frozen(new Pen(Brushes.White, 2));
    private static readonly Pen HighlightPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x4C, 0x9A, 0xFF)), 2.5));

    public SunburstChart()
    {
        _visuals = new VisualCollection(this) { _baseLayer, _hoverLayer };
        ClipToBounds = true;
        Focusable = false;
    }

    public event Action<FileNode?>? HoverChanged;
    public event Action<FileNode>? NodeClicked;
    public event Action? CenterClicked;
    public event Action<FileNode>? NodeContextRequested;
    /// <summary>Raised on the UI thread after each completed render: (segments, milliseconds).</summary>
    public event Action<int, double>? Rendered;

    public FileNode? CenterNode
    {
        get => _center;
        set
        {
            if (ReferenceEquals(_center, value)) return;
            _center = value;
            SetHover(null, false);
            RequestRender();
        }
    }

    public ColorMode ColorMode
    {
        get => _colorMode;
        set { if (_colorMode != value) { _colorMode = value; RequestRender(); } }
    }

    public int MaxDepth
    {
        get => _maxDepth;
        set
        {
            value = Math.Clamp(value, 2, 16);
            if (_maxDepth != value) { _maxDepth = value; RequestRender(); }
        }
    }

    /// <summary>External highlight (e.g. hovering a row in the side list).</summary>
    public FileNode? Highlight
    {
        get => _highlight;
        set { if (!ReferenceEquals(_highlight, value)) { _highlight = value; DrawHover(); } }
    }

    public FileNode? HoveredNode => _hovered;

    // ---------------------------------------------------------------- visuals

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override void OnRender(DrawingContext dc) =>
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));   // makes empty space hit-testable

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        RequestRender();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RequestRender();
    }

    // ---------------------------------------------------------------- rendering pipeline

    private void RequestRender()
    {
        _renderCts?.Cancel();
        var center = _center;
        double w = ActualWidth, h = ActualHeight;
        if (center == null || w < 40 || h < 40)
        {
            _layout = null;
            _bitmap = null;
            DrawBase();
            DrawHover();
            return;
        }

        var cts = _renderCts = new CancellationTokenSource();
        int version = ++_version;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int pw = Math.Max(1, (int)Math.Round(w * scale));
        int ph = Math.Max(1, (int)Math.Round(h * scale));
        var mode = _colorMode;
        int depth = _maxDepth;
        var ct = cts.Token;

        Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var layout = SunburstLayout.Build(center, depth, pw, ph, scale, mode, ct);
            var pixels = new int[pw * ph];
            // 3×3 supersampling normally; 2×2 on very large surfaces (4K+).
            int ss = (long)pw * ph > 3_000_000 ? 2 : 3;
            SunburstRasterizer.Render(layout, pixels, pw, ph, ss, ct);
            var bmp = BitmapSource.Create(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32, null, pixels, pw * 4);
            bmp.Freeze();
            sw.Stop();
            return (layout, bmp, sw.Elapsed.TotalMilliseconds);
        }, ct).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
            {
                _ = t.Exception; // observe
                return;
            }
            if (version != _version) return;
            (_layout, _bitmap, double ms) = t.Result;
            DrawBase();
            RefreshHoverFromMouse();
            DrawHover();
            Rendered?.Invoke(_layout.SegmentCount, ms);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void DrawBase()
    {
        using var dc = _baseLayer.RenderOpen();
        var l = _layout;
        if (l == null || _bitmap == null || _center == null) return;

        double s = l.Scale;
        dc.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelWidth / s, _bitmap.PixelHeight / s));
        DrawLabels(dc, l);
        DrawCenter(dc, l, false);
    }

    private void DrawCenter(DrawingContext dc, SunburstLayout l, bool hover)
    {
        double s = l.Scale;
        var c = new Point(l.CenterX / s, l.CenterY / s);
        double r = l.InnerRadius / s - 2;
        dc.DrawEllipse(hover ? CenterHoverFill : CenterFill, null, c, r, r);

        double ppd = l.Scale;
        double maxW = r * 1.6;
        var name = Text(_center!.Name, TitleFace, Math.Clamp(r / 6, 11, 18), TextBrush, maxW, ppd);
        var size = Text(Format.Size(_center.Size), LabelFace, Math.Clamp(r / 8, 10, 14), DimTextBrush, maxW, ppd);
        double total = name.Height + size.Height;
        dc.DrawText(name, new Point(c.X - name.Width / 2, c.Y - total / 2));
        dc.DrawText(size, new Point(c.X - size.Width / 2, c.Y - total / 2 + name.Height));

        if (_center.Parent != null && r > 40)
        {
            var up = Text("▲ up", LabelFace, 10, DimTextBrush, maxW, ppd);
            dc.DrawText(up, new Point(c.X - up.Width / 2, c.Y + total / 2 + 4));
        }
    }

    private void DrawLabels(DrawingContext dc, SunburstLayout l)
    {
        double s = l.Scale;
        double ringW = l.RingWidth / s;
        if (ringW < 34) return;
        var c = new Point(l.CenterX / s, l.CenterY / s);
        const double fontSize = 11;
        int budget = 400;

        for (int d = 0; d < Math.Min(l.MaxDepth, 4) && budget > 0; d++)
        {
            double r0 = (l.InnerRadius + d * l.RingWidth) / s;
            double rMid = r0 + ringW / 2;
            foreach (var seg in l.Rings[d])
            {
                if (seg.Node == null) continue;
                double span = seg.A1 - seg.A0;
                if (span * rMid < fontSize + 4) continue;
                if (--budget < 0) break;

                var brush = ColorUtil.Luminance(seg.Color) > 0.55 ? DarkLabel : LightLabel;
                double mid = (seg.A0 + seg.A1) / 2;
                double deg = mid * 180 / Math.PI;
                double arcRoom = Math.Min(span * rMid * 0.85, 280);

                if (arcRoom > Math.Max(48, ringW - 10) && ringW >= fontSize + 8)
                {
                    // Wide, shallow segment: run the text along the arc (tangential),
                    // flipped on the bottom half so it reads left-to-right.
                    var ft = Text(seg.Node.Name, LabelFace, fontSize, brush, arcRoom, s);
                    bool bottom = deg > 90 && deg < 270;
                    dc.PushTransform(new RotateTransform(bottom ? deg + 180 : deg, c.X, c.Y));
                    double y = bottom ? c.Y + rMid - ft.Height / 2 : c.Y - rMid - ft.Height / 2;
                    dc.DrawText(ft, new Point(c.X - ft.Width / 2, y));
                    dc.Pop();
                }
                else
                {
                    // Narrow segment: text runs radially; flipped on the left half.
                    var ft = Text(seg.Node.Name, LabelFace, fontSize, brush, ringW - 10, s);
                    bool left = deg > 180;
                    dc.PushTransform(new RotateTransform(left ? deg + 90 : deg - 90, c.X, c.Y));
                    double x = left ? c.X - rMid - ft.Width / 2 : c.X + rMid - ft.Width / 2;
                    dc.DrawText(ft, new Point(x, c.Y - ft.Height / 2));
                    dc.Pop();
                }
            }
        }
    }

    private static FormattedText Text(string s, Typeface face, double size, Brush brush, double maxWidth, double ppd) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, ppd)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };

    private void DrawHover()
    {
        using var dc = _hoverLayer.RenderOpen();
        var l = _layout;
        if (l == null || _center == null) return;

        if (_hoverCenter)
        {
            DrawCenter(dc, l, true);
            return;
        }

        if (_highlight != null && !ReferenceEquals(_highlight, _hovered))
            DrawOutline(dc, l, _highlight, null, HighlightPen);
        if (_hovered != null)
            DrawOutline(dc, l, _hovered, HoverFill, HoverPen);
    }

    private static void DrawOutline(DrawingContext dc, SunburstLayout l, FileNode node, Brush? fill, Pen pen)
    {
        if (!l.TryGetSegment(node, out var seg)) return;
        double s = l.Scale;
        var c = new Point(l.CenterX / s, l.CenterY / s);
        double r0 = (l.InnerRadius + (seg.Depth - 1) * l.RingWidth) / s + 1;
        double r1 = (l.InnerRadius + seg.Depth * l.RingWidth) / s;
        dc.DrawGeometry(fill, pen, Sector(c, r0, r1, seg.A0, seg.A1));
    }

    private static StreamGeometry Sector(Point c, double r0, double r1, double a0, double a1)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            double am = (a0 + a1) / 2;   // two half-arcs: handles full circles cleanly
            ctx.BeginFigure(P(c, r0, a0), true, true);
            ctx.LineTo(P(c, r1, a0), true, true);
            ctx.ArcTo(P(c, r1, am), new Size(r1, r1), 0, false, SweepDirection.Clockwise, true, true);
            ctx.ArcTo(P(c, r1, a1), new Size(r1, r1), 0, false, SweepDirection.Clockwise, true, true);
            ctx.LineTo(P(c, r0, a1), true, true);
            ctx.ArcTo(P(c, r0, am), new Size(r0, r0), 0, false, SweepDirection.Counterclockwise, true, true);
            ctx.ArcTo(P(c, r0, a0), new Size(r0, r0), 0, false, SweepDirection.Counterclockwise, true, true);
        }
        g.Freeze();
        return g;
    }

    private static Point P(Point c, double r, double a) => new(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a));

    // ---------------------------------------------------------------- input

    private (FileNode? Node, bool IsCenter) Hit(Point p)
    {
        var l = _layout;
        if (l == null) return (null, false);
        return l.HitTest(p.X * l.Scale, p.Y * l.Scale);
    }

    private void SetHover(FileNode? node, bool center)
    {
        if (ReferenceEquals(node, _hovered) && center == _hoverCenter) return;
        _hovered = node;
        _hoverCenter = center;
        Cursor = node != null || (center && _center?.Parent != null) ? Cursors.Hand : null;
        DrawHover();
        HoverChanged?.Invoke(node);
    }

    private void RefreshHoverFromMouse()
    {
        if (!IsMouseOver) { _hovered = null; _hoverCenter = false; return; }
        var (n, c) = Hit(Mouse.GetPosition(this));
        _hovered = n;
        _hoverCenter = c;
        HoverChanged?.Invoke(n);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var (n, c) = Hit(e.GetPosition(this));
        SetHover(n, c);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(null, false);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var (n, c) = Hit(e.GetPosition(this));
        if (c) CenterClicked?.Invoke();
        else if (n != null) NodeClicked?.Invoke(n);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        var (n, c) = Hit(e.GetPosition(this));
        var target = n ?? (c ? _center : null);
        if (target != null)
        {
            NodeContextRequested?.Invoke(target);
            e.Handled = true;
        }
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
