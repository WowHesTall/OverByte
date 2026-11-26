using System.Diagnostics;
using OverByte.Core;

// Usage: OverByte.Bench <path> [threads,threads,...] [--baseline]
//   Scans <path> with each thread count, verifies every run produces identical
//   totals, then times parallel layout + rasterisation of the result.

if (args.Length == 0)
{
    Console.WriteLine("usage: OverByte.Bench <path> [1,2,4,8,16,32] [--baseline]");
    return 1;
}

string path = args[0];
int[] threadCounts = args.Length > 1 && !args[1].StartsWith("--")
    ? args[1].Split(',').Select(int.Parse).ToArray()
    : new[] { 1, 2, 4, 8, Environment.ProcessorCount, Environment.ProcessorCount * 2 };
bool baseline = args.Contains("--baseline");

Console.WriteLine($"Path: {path}   Logical cores: {Environment.ProcessorCount}   Server GC: {System.Runtime.GCSettings.IsServerGC}");
Console.WriteLine();

// Warm the OS file-system cache so runs compare CPU/parallel efficiency, not cold-disk luck.
new ParallelScanner().Scan(path, Environment.ProcessorCount * 2);

ScanResult? reference = null;
Console.WriteLine($"{"threads",8} {"time",10} {"files",12} {"dirs",10} {"size",12} {"items/s",12} {"speed-up",9}");
double? single = null;
foreach (int t in threadCounts)
{
    GC.Collect();
    var r = new ParallelScanner().Scan(path, t);
    double rate = (r.Files + r.Directories) / r.Elapsed.TotalSeconds;
    single ??= r.Elapsed.TotalSeconds;
    Console.WriteLine($"{t,8} {Format.Duration(r.Elapsed),10} {r.Files,12:N0} {r.Directories,10:N0} {Format.Size(r.Bytes),12} {rate,12:N0} {single / r.Elapsed.TotalSeconds,8:0.0}x");

    if (reference == null) reference = r;
    else if (r.Root.Size != reference.Root.Size || r.Root.FileCount != reference.Root.FileCount)
        Console.WriteLine($"   !! totals differ from first run (files {r.Root.FileCount:N0} vs {reference.Root.FileCount:N0}, size {r.Root.Size:N0} vs {reference.Root.Size:N0}) — files changed during scan?");

    // Internal consistency: aggregated tree totals must equal the live counters.
    if (r.Root.Size != r.Bytes || r.Root.FileCount != r.Files || r.Root.DirCount + 1 != r.Directories)
        Console.WriteLine($"   !! tree aggregation mismatch: size {r.Root.Size} vs {r.Bytes}, files {r.Root.FileCount} vs {r.Files}, dirs {r.Root.DirCount + 1} vs {r.Directories}");
}

if (baseline)
{
    GC.Collect();
    var sw = Stopwatch.StartNew();
    long files = 0, bytes = 0;
    var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
    foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", opts)) { files++; bytes += f.Length; }
    sw.Stop();
    Console.WriteLine($"\nBaseline (.NET DirectoryInfo.EnumerateFiles, 1 thread): {Format.Duration(sw.Elapsed)}, {files:N0} files, {Format.Size(bytes)}");
}

// Rendering pipeline.
var root = reference!.Root;
Console.WriteLine();
foreach (var (w, h) in new[] { (1200, 900), (2400, 1800) })
{
    for (int pass = 0; pass < 2; pass++)
    {
        var sw = Stopwatch.StartNew();
        var layout = SunburstLayout.Build(root, 8, w, h, 1.0, ColorMode.ByFolder, default);
        double layoutMs = sw.Elapsed.TotalMilliseconds;
        var pixels = new int[w * h];
        sw.Restart();
        SunburstRasterizer.Render(layout, pixels, w, h, 3, default);
        double rasterMs = sw.Elapsed.TotalMilliseconds;
        if (pass == 1)
        {
            Console.WriteLine($"Render {w}x{h}: {layout.SegmentCount:N0} segments, layout {layoutMs:0.0} ms, raster (3x3 AA) {rasterMs:0.0} ms");
            if (Environment.GetEnvironmentVariable("OVERBYTE_BMP") is { } bmpPath && w == 1200) WriteBmp(bmpPath, pixels, w, h);
        }
    }
}

{
    var sw = Stopwatch.StartNew();
    var stats = SubtreeStats.Compute(root, 100, default);
    Console.WriteLine($"Subtree stats (types + top 100 files): {sw.Elapsed.TotalMilliseconds:0.0} ms; largest file: {stats.LargestFiles.FirstOrDefault()?.FullPath}");
    if (stats.BytesByCategory.Sum() != root.Size) Console.WriteLine("   !! category totals do not match tree size");
    Console.WriteLine($"Heaviest folder (direct bytes): {stats.HeaviestFolders.FirstOrDefault()?.FullPath} = {Format.Size(stats.HeaviestFolders.FirstOrDefault()?.DirectBytes ?? 0)}");
    Console.WriteLine($"Size on disk (est.): {Format.Size(root.AllocatedSize)} vs logical {Format.Size(root.Size)}");
}

// Export round-trips: every format, then parse back and check counts/totals.
if (Environment.GetEnvironmentVariable("OVERBYTE_EXPORT_DIR") is { } exportDir)
{
    Directory.CreateDirectory(exportDir);
    long expectedRows = root.FileCount + root.DirCount + 1;
    Console.WriteLine();
    foreach (var fmt in Enum.GetValues<ExportFormat>())
    {
        string file = Path.Combine(exportDir, "export." + fmt.ToString().ToLowerInvariant());
        var s = TreeExporter.Export(root, file, fmt, new ExportOptions());
        string check = fmt switch
        {
            ExportFormat.Json => CheckJson(file, root),
            ExportFormat.Xml => CheckXml(file, root),
            _ => CheckDelimited(file, s.Rows),
        };
        Console.WriteLine($"Export {fmt,-4}: {s.Rows,12:N0} rows {Format.Size(s.Bytes),10} in {Format.Duration(s.Elapsed),7}" +
                          $"  rows {(s.Rows == expectedRows ? "OK" : $"!! expected {expectedRows:N0}")}  parse {check}");
    }

    var filtered = TreeExporter.Export(root, Path.Combine(exportDir, "filtered.json"), ExportFormat.Json,
        new ExportOptions { IncludeFiles = false, MaxDepth = 3, MinSize = 100L << 20 });
    Console.WriteLine($"Export JSON (folders only, depth 3, >=100MB): {filtered.Rows:N0} rows, parse {CheckJson(Path.Combine(exportDir, "filtered.json"), root)}");
}
return 0;

static string CheckJson(string file, FileNode root)
{
    try
    {
        using var fs = File.OpenRead(file);
        using var doc = System.Text.Json.JsonDocument.Parse(fs);
        long size = doc.RootElement.GetProperty("root").GetProperty("size").GetInt64();
        return size == root.Size ? "OK" : $"!! root size {size} != {root.Size}";
    }
    catch (Exception ex) { return "!! " + ex.Message; }
}

static string CheckXml(string file, FileNode root)
{
    try
    {
        long elements = 0;
        using var reader = System.Xml.XmlReader.Create(file);
        while (reader.Read())
            if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Name is "folder" or "file") elements++;
        long expected = root.FileCount + root.DirCount + 1;
        return elements == expected ? "OK" : $"!! {elements} elements != {expected}";
    }
    catch (Exception ex) { return "!! " + ex.Message; }
}

static string CheckDelimited(string file, long rows)
{
    // Count records honouring quoted newlines.
    long records = 0;
    bool inQuotes = false;
    using var r = new StreamReader(file);
    int ch;
    while ((ch = r.Read()) >= 0)
    {
        if (ch == '"') inQuotes = !inQuotes;
        else if (ch == '\n' && !inQuotes) records++;
    }
    return records == rows + 1 ? "OK" : $"!! {records} records != {rows + 1}";
}

// Minimal 32-bit BMP writer (composited over the app background) for eyeballing output.
static void WriteBmp(string file, int[] px, int w, int h)
{
    using var bw = new BinaryWriter(File.Create(file));
    int size = 54 + w * h * 4;
    bw.Write((byte)'B'); bw.Write((byte)'M'); bw.Write(size); bw.Write(0); bw.Write(54);
    bw.Write(40); bw.Write(w); bw.Write(-h); bw.Write((short)1); bw.Write((short)32);
    bw.Write(0); bw.Write(w * h * 4); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
    const uint bg = 0x15171C;
    foreach (int p in px)
    {
        uint v = (uint)p, a = v >> 24, inv = 255 - a;
        uint r = ((v >> 16) & 0xFF) + ((bg >> 16) & 0xFF) * inv / 255;
        uint g = ((v >> 8) & 0xFF) + ((bg >> 8) & 0xFF) * inv / 255;
        uint b = (v & 0xFF) + (bg & 0xFF) * inv / 255;
        bw.Write((int)(0xFF000000 | (r << 16) | (g << 8) | b));
    }
}
