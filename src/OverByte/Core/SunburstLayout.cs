namespace OverByte.Core;

public enum ColorMode
{
    ByFolder,
    ByFileType,
}

/// <summary>One annular sector of the sunburst. <see cref="Node"/> is null for the
/// grey "too small to show" remainder at the end of a parent's span.</summary>
public readonly record struct Segment(FileNode? Node, int Depth, double A0, double A1, uint Color);

/// <summary>
/// Geometry of a sunburst, in device pixels. Built in parallel: the first few rings
/// are laid out until there is a wide enough "frontier" of directories, then each
/// frontier subtree is laid out on its own core and the rings are stitched back
/// together in angular order (so every ring stays sorted for binary-search hit tests).
/// </summary>
public sealed class SunburstLayout
{
    public const uint RemainderColor = 0xFF2B2F38;

    private SunburstLayout(FileNode center, int maxDepth, double cx, double cy, double r0, double ringWidth, double scale)
    {
        Center = center;
        MaxDepth = maxDepth;
        CenterX = cx;
        CenterY = cy;
        InnerRadius = r0;
        RingWidth = ringWidth;
        Scale = scale;
        Rings = new Segment[maxDepth][];
    }

    public FileNode Center { get; }
    public int MaxDepth { get; }
    public double CenterX { get; }
    public double CenterY { get; }
    public double InnerRadius { get; }
    public double RingWidth { get; }
    public double OuterRadius => InnerRadius + RingWidth * MaxDepth;
    /// <summary>Device pixels per DIP.</summary>
    public double Scale { get; }
    /// <summary>Rings[d] holds depth d+1, sorted by A0.</summary>
    public Segment[][] Rings { get; }
    public int SegmentCount { get; private set; }
    private Dictionary<FileNode, Segment> _index = new();

    public bool TryGetSegment(FileNode node, out Segment seg) => _index.TryGetValue(node, out seg);

    /// <summary>Hit test in device pixels. Returns (segment node, isCenter).</summary>
    public (FileNode? Node, bool IsCenter) HitTest(double x, double y)
    {
        double dx = x - CenterX, dy = y - CenterY;
        double r = Math.Sqrt(dx * dx + dy * dy);
        if (r < InnerRadius) return (null, true);
        int depth = (int)((r - InnerRadius) / RingWidth);
        if (depth >= MaxDepth) return (null, false);
        var ring = Rings[depth];
        double a = Angle(dx, dy);
        int i = Find(ring, a);
        return i >= 0 && a < ring[i].A1 ? (ring[i].Node, false) : (null, false);
    }

    /// <summary>Angle clockwise from 12 o'clock, in [0, 2Ï€).</summary>
    public static double Angle(double dx, double dy)
    {
        double a = Math.Atan2(dx, -dy);
        return a < 0 ? a + Math.Tau : a;
    }

    /// <summary>Index of the last segment with A0 ≤ a, or -1.</summary>
    public static int Find(Segment[] ring, double a)
    {
        int lo = 0, hi = ring.Length - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (ring[mid].A0 <= a) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans;
    }

    public static SunburstLayout Build(
        FileNode center, int maxDepth, double widthPx, double heightPx, double scale,
        ColorMode mode, CancellationToken ct, double minArcPx = 1.25)
    {
        double cx = widthPx / 2, cy = heightPx / 2;
        double radius = Math.Max(10, Math.Min(widthPx, heightPx) / 2 - 6 * scale);
        double r0 = radius * 0.16;
        double ringW = (radius - r0) / maxDepth;
        var layout = new SunburstLayout(center, maxDepth, cx, cy, r0, ringW, scale);
        var ctx = new Ctx(layout, mode, minArcPx);

        var rings = new List<Segment>[maxDepth];
        for (int d = 0; d < maxDepth; d++) rings[d] = new List<Segment>();

        // Phase 1: sequential breadth-first expansion until the frontier is wide
        // enough to keep every core busy.
        int target = Environment.ProcessorCount * 6;
        var frontier = new List<Segment>();
        ctx.LayoutChildren(center, 1, 0, Math.Tau, rings[0], null);
        frontier.AddRange(rings[0]);
        int expandedDepth = 1;
        while (expandedDepth < maxDepth && CountDirs(frontier) < target && frontier.Count > 0)
        {
            var next = rings[expandedDepth];
            foreach (var s in frontier)
                if (s.Node is { IsDirectory: true } n)
                    ctx.LayoutChildren(n, expandedDepth + 1, s.A0, s.A1, next, null);
            frontier = new List<Segment>(next);
            expandedDepth++;
        }

        // Phase 2: each frontier subtree on its own core.
        if (expandedDepth < maxDepth && frontier.Count > 0)
        {
            var locals = new List<Segment>[frontier.Count][];
            Parallel.For(0, frontier.Count,
                new ParallelOptions { CancellationToken = ct },
                i =>
                {
                    var s = frontier[i];
                    if (s.Node is not { IsDirectory: true } n || n.Children.Length == 0) return;
                    var local = new List<Segment>[maxDepth];
                    ctx.LayoutChildren(n, s.Depth + 1, s.A0, s.A1, null, local);
                    locals[i] = local;
                });

            for (int d = expandedDepth; d < maxDepth; d++)
                foreach (var local in locals)
                    if (local?[d] is { } list) rings[d].AddRange(list);
        }

        ct.ThrowIfCancellationRequested();

        int total = 0;
        var index = new Dictionary<FileNode, Segment>();
        for (int d = 0; d < maxDepth; d++)
        {
            layout.Rings[d] = rings[d].ToArray();
            total += layout.Rings[d].Length;
            foreach (var s in layout.Rings[d])
                if (s.Node != null) index[s.Node] = s;
        }
        layout.SegmentCount = total;
        layout._index = index;
        return layout;
    }

    private static int CountDirs(List<Segment> segs)
    {
        int n = 0;
        foreach (var s in segs) if (s.Node is { IsDirectory: true, Children.Length: > 0 }) n++;
        return n;
    }

    private sealed class Ctx
    {
        private readonly SunburstLayout _l;
        private readonly ColorMode _mode;
        private readonly double _minArc;

        public Ctx(SunburstLayout l, ColorMode mode, double minArc)
        {
            _l = l;
            _mode = mode;
            _minArc = minArc;
        }

        /// <summary>
        /// Lays out the children of <paramref name="node"/> at <paramref name="depth"/>.
        /// With <paramref name="single"/> set, only that one ring is produced (phase 1);
        /// otherwise recurses, appending into the per-depth <paramref name="local"/> lists.
        /// </summary>
        public void LayoutChildren(FileNode node, int depth, double a0, double a1,
            List<Segment>? single, List<Segment>[]? local)
        {
            if (depth > _l.MaxDepth || node.Size <= 0) return;
            double rOuter = _l.InnerRadius + depth * _l.RingWidth;
            double scale = (a1 - a0) / node.Size;
            var target = single ?? (local![depth - 1] ??= new List<Segment>());
            double a = a0;

            foreach (var child in node.Children)
            {
                if (child.Size <= 0) break;   // sorted descending: the rest are empty
                double span = child.Size * scale;
                if (span * rOuter < _minArc) break;

                var seg = new Segment(child, depth, a, a + span, ColorFor(child, depth, a + span / 2));
                target.Add(seg);
                if (single == null && child.IsDirectory && child.Children.Length > 0)
                    LayoutChildren(child, depth + 1, a, a + span, null, local);
                a += span;
            }

            // Everything too small to draw individually becomes one muted sliver.
            if ((a1 - a) * rOuter >= 1.0)
                target.Add(new Segment(null, depth, a, a1, RemainderColor));
        }

        private uint ColorFor(FileNode n, int depth, double midAngle)
        {
            if (_mode == ColorMode.ByFileType)
            {
                if (!n.IsDirectory) return FileTypes.ColorOf(FileTypes.Categorise(n));
                return ColorUtil.Hsl(220, 0.14, 0.22 + depth * 0.03);
            }

            double hue = midAngle * 180 / Math.PI;
            return n.IsDirectory
                ? ColorUtil.Hsl(hue, Math.Max(0.35, 0.72 - depth * 0.05), Math.Min(0.66, 0.42 + depth * 0.035))
                : ColorUtil.Hsl(hue, 0.22, 0.58);
        }
    }
}

public static class ColorUtil
{
    public static uint Hsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360;
        double r, g, b;
        if (s <= 0) r = g = b = l;
        else
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            double p = 2 * l - q;
            r = Hue(p, q, h + 1.0 / 3);
            g = Hue(p, q, h);
            b = Hue(p, q, h - 1.0 / 3);
        }
        return 0xFF000000u | ((uint)(r * 255 + 0.5) << 16) | ((uint)(g * 255 + 0.5) << 8) | (uint)(b * 255 + 0.5);

        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
    }

    /// <summary>Relative luminance 0..1 (sRGB approximation).</summary>
    public static double Luminance(uint argb) =>
        (0.2126 * ((argb >> 16) & 0xFF) + 0.7152 * ((argb >> 8) & 0xFF) + 0.0722 * (argb & 0xFF)) / 255;
}
