using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// OverByte icon: a small sunburst (centre disc, one full ring, a partial outer ring)
// on a dark rounded square. The geometry lives here once and is emitted as SVG for
// the README and as PNG/ICO for the app, so they can never drift apart.

const double View = 256, C = View / 2;

var segments = new (double R0, double R1, double A0, double A1, string Fill)[]
{
    // inner ring (full circle)
    (40, 76,   0, 150, "#4C9AFF"),
    (40, 76, 150, 245, "#2EC4A6"),
    (40, 76, 245, 315, "#F2B33D"),
    (40, 76, 315, 360, "#F26D6D"),
    // outer ring (only the bigger folders go deeper)
    (82, 112,   0,  92, "#7DB6FF"),
    (82, 112,  92, 150, "#3D84E6"),
    (82, 112, 150, 215, "#5ED6BE"),
    (82, 112, 245, 292, "#F5C76A"),
};
const string Bg = "#15171C", Centre = "#E6E8EC";
const double CornerRadius = 56, CentreRadius = 30, Gap = 4;

string root = FindRepoRoot();
string assets = Path.Combine(root, "assets");
Directory.CreateDirectory(assets);

File.WriteAllText(Path.Combine(assets, "overbyte.svg"), BuildSvg(), new UTF8Encoding(false));

int[] icoSizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
Dictionary<int, byte[]> pngs = null!;
var sta = new Thread(() => pngs = icoSizes.ToDictionary(s => s, Render)); // WPF visuals need STA
sta.SetApartmentState(ApartmentState.STA);
sta.Start(); sta.Join();
File.WriteAllBytes(Path.Combine(assets, "overbyte-256.png"), pngs[256]);
File.WriteAllBytes(Path.Combine(root, "src", "OverByte", "OverByte.ico"), BuildIco(pngs));
Console.WriteLine($"Wrote assets/overbyte.svg, assets/overbyte-256.png, src/OverByte/OverByte.ico ({icoSizes.Length} sizes)");

// ---- geometry -------------------------------------------------------------

// Angles are degrees clockwise from 12 o'clock, matching the app's layout.
static Point P(double r, double deg)
{
    double a = deg * Math.PI / 180;
    return new Point(C + r * Math.Sin(a), C - r * Math.Cos(a));
}

// An annular sector shrunk by half the gap on every side, so neighbours are
// separated by a constant-width channel.
static (Point o0, Point o1, Point i1, Point i0, double ro, double ri, bool large) Sector(
    double r0, double r1, double a0, double a1)
{
    double ri = r0 + Gap / 2, ro = r1 - Gap / 2;
    double padO = Gap / 2 / ro * 180 / Math.PI, padI = Gap / 2 / ri * 180 / Math.PI;
    return (P(ro, a0 + padO), P(ro, a1 - padO), P(ri, a1 - padI), P(ri, a0 + padI),
            ro, ri, a1 - a0 > 180);
}

// ---- SVG ------------------------------------------------------------------

string BuildSvg()
{
    var inv = CultureInfo.InvariantCulture;
    string F(double v) => Math.Round(v, 2).ToString(inv);
    var sb = new StringBuilder();
    sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {View} {View}\" width=\"{View}\" height=\"{View}\">\n");
    sb.Append("  <title>OverByte</title>\n");
    sb.Append($"  <rect width=\"{View}\" height=\"{View}\" rx=\"{CornerRadius}\" fill=\"{Bg}\"/>\n");
    foreach (var s in segments)
    {
        var (o0, o1, i1, i0, ro, ri, large) = Sector(s.R0, s.R1, s.A0, s.A1);
        int l = large ? 1 : 0;
        sb.Append($"  <path fill=\"{s.Fill}\" d=\"M{F(o0.X)} {F(o0.Y)}A{F(ro)} {F(ro)} 0 {l} 1 {F(o1.X)} {F(o1.Y)}" +
                  $"L{F(i1.X)} {F(i1.Y)}A{F(ri)} {F(ri)} 0 {l} 0 {F(i0.X)} {F(i0.Y)}Z\"/>\n");
    }
    sb.Append($"  <circle cx=\"{C}\" cy=\"{C}\" r=\"{CentreRadius}\" fill=\"{Centre}\"/>\n");
    sb.Append("</svg>\n");
    return sb.ToString();
}

// ---- raster ---------------------------------------------------------------

byte[] Render(int px)
{
    var brush = (string hex) => { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; };
    var visual = new DrawingVisual();
    using (var dc = visual.RenderOpen())
    {
        dc.PushTransform(new ScaleTransform(px / View, px / View));
        dc.DrawRoundedRectangle(brush(Bg), null, new Rect(0, 0, View, View), CornerRadius, CornerRadius);
        foreach (var s in segments)
        {
            var (o0, o1, i1, i0, ro, ri, large) = Sector(s.R0, s.R1, s.A0, s.A1);
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(o0, true, true);
                ctx.ArcTo(o1, new Size(ro, ro), 0, large, SweepDirection.Clockwise, true, false);
                ctx.LineTo(i1, true, false);
                ctx.ArcTo(i0, new Size(ri, ri), 0, large, SweepDirection.Counterclockwise, true, false);
            }
            g.Freeze();
            dc.DrawGeometry(brush(s.Fill), null, g);
        }
        dc.DrawEllipse(brush(Centre), null, new Point(C, C), CentreRadius, CentreRadius);
        dc.Pop();
    }
    var bmp = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
    bmp.Render(visual);
    var enc = new PngBitmapEncoder();
    enc.Frames.Add(BitmapFrame.Create(bmp));
    using var ms = new MemoryStream();
    enc.Save(ms);
    return ms.ToArray();
}

// ICO container with PNG-compressed entries (supported since Windows Vista).
static byte[] BuildIco(Dictionary<int, byte[]> images)
{
    using var ms = new MemoryStream();
    using var w = new BinaryWriter(ms);
    w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)images.Count);
    int offset = 6 + 16 * images.Count;
    foreach (var (size, data) in images)
    {
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0); w.Write((byte)0);
        w.Write((ushort)1); w.Write((ushort)32);
        w.Write(data.Length); w.Write(offset);
        offset += data.Length;
    }
    foreach (var data in images.Values) w.Write(data);
    return ms.ToArray();
}

static string FindRepoRoot()
{
    for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "OverByte.sln"))) return d.FullName;
    throw new InvalidOperationException("Run from inside the OverByte repository.");
}
