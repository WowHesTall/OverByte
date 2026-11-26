namespace OverByte.Core;

/// <summary>
/// Multi-core software rasteriser for a <see cref="SunburstLayout"/>.
///
/// A sunburst is a lookup in polar space: for each pixel, radius → ring and
/// angle → segment (binary search). That makes it embarrassingly parallel, so
/// rows are rendered with Parallel.For across all cores.
///
/// Anti-aliasing is adaptive: each pixel is sampled once at its centre, which also
/// yields the distance to the nearest edge. Only pixels within ~1px of an edge are
/// supersampled N×N; flat interiors (the vast majority) cost a single lookup.
/// Output is premultiplied BGRA (WPF Pbgra32), transparent outside the chart.
/// </summary>
public static class SunburstRasterizer
{
    public static void Render(SunburstLayout layout, int[] pixels, int width, int height,
        int supersample, CancellationToken ct)
    {
        int ss = Math.Clamp(supersample, 1, 4);
        var ctx = new Ctx(layout);
        double cx = layout.CenterX, cy = layout.CenterY, rMax = layout.OuterRadius;

        // Only rows/columns that can intersect the disc need work.
        int yStart = Math.Max(0, (int)Math.Floor(cy - rMax - 1));
        int yEnd = Math.Min(height, (int)Math.Ceiling(cy + rMax + 1));
        int xStart = Math.Max(0, (int)Math.Floor(cx - rMax - 1));
        int xEnd = Math.Min(width, (int)Math.Ceiling(cx + rMax + 1));

        Array.Clear(pixels);

        double step = 1.0 / ss, offset = step / 2;
        uint samples = (uint)(ss * ss);

        Parallel.For(yStart, yEnd, new ParallelOptions { CancellationToken = ct }, y =>
        {
            int rowBase = y * width;
            double pyc = y + 0.5 - cy;
            for (int x = xStart; x < xEnd; x++)
            {
                double pxc = x + 0.5 - cx;
                uint c = ctx.Sample(pxc, pyc, out double edge);

                if (edge > 0.75 || ss == 1)
                {
                    if (c != 0) pixels[rowBase + x] = (int)c;
                    continue;
                }

                // Edge pixel: supersample.
                uint sa = 0, sr = 0, sg = 0, sb = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    double py = y + offset + sy * step - cy;
                    for (int sx = 0; sx < ss; sx++)
                    {
                        uint s = ctx.Sample(x + offset + sx * step - cx, py, out _);
                        if (s == 0) continue;
                        sa += 255;
                        sr += (s >> 16) & 0xFF;
                        sg += (s >> 8) & 0xFF;
                        sb += s & 0xFF;
                    }
                }
                if (sa == 0) continue;
                // Average of opaque samples over all samples == premultiplied colour.
                pixels[rowBase + x] = (int)(((sa / samples) << 24) | ((sr / samples) << 16) | ((sg / samples) << 8) | (sb / samples));
            }
        });
    }

    private sealed class Ctx
    {
        private readonly double _r0, _ringW, _rMax, _gap, _ringGap;
        private readonly Segment[][] _rings;
        private readonly int _maxDepth;

        public Ctx(SunburstLayout l)
        {
            _r0 = l.InnerRadius;
            _ringW = l.RingWidth;
            _rMax = l.OuterRadius;
            _gap = 0.5 * l.Scale;       // half the radial separator width, device px
            _ringGap = 1.0 * l.Scale;   // gap between rings
            _rings = l.Rings;
            _maxDepth = l.MaxDepth;
        }

        /// <summary>Colour at a point (0 = transparent) plus the distance in pixels
        /// to the nearest colour boundary, used to decide whether to supersample.</summary>
        public uint Sample(double px, double py, out double edge)
        {
            double r = Math.Sqrt(px * px + py * py);
            if (r < _r0) { edge = _r0 - r; return 0; }
            if (r >= _rMax) { edge = r - _rMax; return 0; }

            double rr = r - _r0;
            int depth = (int)(rr / _ringW);
            if (depth >= _maxDepth) { edge = 0; return 0; }

            double t = rr - depth * _ringW;
            if (t < _ringGap) { edge = Math.Min(_ringGap - t, t); return 0; }
            double radialEdge = Math.Min(t - _ringGap, _ringW - t);

            var ring = _rings[depth];
            if (ring.Length == 0) { edge = radialEdge; return 0; }

            double a = SunburstLayout.Angle(px, py);
            int i = SunburstLayout.Find(ring, a);

            if (i >= 0 && a < ring[i].A1)
            {
                ref readonly var seg = ref ring[i];
                double d0 = (a - seg.A0) * r - _gap;
                double d1 = (seg.A1 - a) * r - _gap;
                double d = Math.Min(d0, d1);
                if (d < 0) { edge = Math.Min(-d, radialEdge); return 0; }   // in a separator
                edge = Math.Min(d, radialEdge);
                return seg.Color;
            }

            // Empty angular gap in this ring: distance to the neighbouring segments.
            double lo = i >= 0 ? ring[i].A1 : 0;
            double hi = i + 1 < ring.Length ? ring[i + 1].A0 : Math.Tau;
            edge = Math.Min(radialEdge, Math.Min(a - lo, hi - a) * r);
            return 0;
        }
    }
}
