using System.Globalization;
using System.Text;

namespace OverByte.Core;

public enum ExportFormat
{
    Csv,
    Tsv,
    Json,
    Xml,
}

public sealed record ExportOptions
{
    public bool IncludeFiles { get; init; } = true;
    /// <summary>Levels below the export root to include (0 = root only).</summary>
    public int MaxDepth { get; init; } = int.MaxValue;
    /// <summary>Items smaller than this are omitted (and so is everything beneath them).</summary>
    public long MinSize { get; init; }
}

public sealed record ExportSummary(long Rows, long Bytes, TimeSpan Elapsed);

/// <summary>
/// Streams a subtree to CSV / TSV / JSON / XML using all cores.
///
/// The tree is cut into a "skeleton" of large directories (written sequentially:
/// just their open/close records) and many independent "chunks" (whole subtrees of
/// balanced size). Chunks are serialised in parallel in ordered windows and written
/// in document order, so output is deterministic and memory stays bounded to one
/// window of text no matter how big the tree is.
/// </summary>
public static class TreeExporter
{
    public static ExportSummary Export(FileNode root, string path, ExportFormat format, ExportOptions options,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var fmt = Writer.For(format, options);

        long totalWeight = Weight(root);
        long chunkTarget = Math.Max(4000, totalWeight / (Environment.ProcessorCount * 32L));
        var plan = new List<PlanItem>();
        BuildPlan(plan, root, root.FullPath, 0, true, options, chunkTarget);

        var utf8 = new UTF8Encoding(false);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        // CSV/TSV get a BOM so Excel detects UTF-8; JSON/XML must not have one.
        if (format is ExportFormat.Csv or ExportFormat.Tsv) stream.Write(Encoding.UTF8.Preamble);

        var sb = new StringBuilder(4096);
        void Flush()
        {
            if (sb.Length == 0) return;
            stream.Write(utf8.GetBytes(sb.ToString()));
            sb.Clear();
        }

        fmt.Header(sb, root);
        Flush();

        var chunkPositions = new List<int>();
        for (int i = 0; i < plan.Count; i++)
            if (plan[i].Kind == PlanKind.Chunk) chunkPositions.Add(i);

        int window = Environment.ProcessorCount * 4;

        // Workers serialise *and* UTF-8 encode a window of chunks; while the writer
        // thread streams window N to disk, window N+1 is already being built.
        // Allocation discipline matters here: the scanned tree can be millions of live
        // objects, and every full GC has to walk it. So each worker reuses one
        // StringBuilder, and bytes go into pooled buffers that are returned after writing.
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        Task<(byte[][] Bytes, int[] Lengths, long[] Rows)> StartWindow(int w) => Task.Run(() =>
        {
            int count = Math.Min(window, chunkPositions.Count - w);
            var bytes = new byte[count][];
            var lengths = new int[count];
            var rowCounts = new long[count];
            Parallel.For(0, count, new ParallelOptions { CancellationToken = ct },
                () => new StringBuilder(256 * 1024),
                (i, _, local) =>
                {
                    local.Clear();
                    var item = plan[chunkPositions[w + i]];
                    rowCounts[i] = fmt.Subtree(local, item.Node, item.Path, item.Depth, item.First);
                    (bytes[i], lengths[i]) = Encode(local, utf8, pool);
                    return local;
                },
                _ => { });
            return (bytes, lengths, rowCounts);
        }, ct);

        var oldLatency = System.Runtime.GCSettings.LatencyMode;
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        try
        {
            int next = 0;            // next plan item to write
            long rows = 0, doneWeight = 0;
            var pending = chunkPositions.Count > 0 ? StartWindow(0) : null;

            for (int w = 0; w < chunkPositions.Count; w += window)
            {
                var (bytes, lengths, rowCounts) = pending!.GetAwaiter().GetResult();
                pending = w + window < chunkPositions.Count ? StartWindow(w + window) : null;

                int last = chunkPositions[w + bytes.Length - 1];
                int t = 0;
                for (; next <= last; next++)
                {
                    var item = plan[next];
                    if (item.Kind == PlanKind.Chunk)
                    {
                        Flush();
                        stream.Write(bytes[t], 0, lengths[t]);
                        pool.Return(bytes[t]);
                        rows += rowCounts[t];
                        doneWeight += Weight(item.Node);
                        t++;
                    }
                    else
                    {
                        rows += WriteSkeleton(fmt, sb, item);
                    }
                }
                Flush();
                progress?.Report(totalWeight == 0 ? 1 : (double)doneWeight / totalWeight);
            }

            for (; next < plan.Count; next++)
                rows += WriteSkeleton(fmt, sb, plan[next]);

            fmt.Footer(sb);
            Flush();
            stream.Flush();
            progress?.Report(1);
            return new ExportSummary(rows, stream.Length, sw.Elapsed);
        }
        finally
        {
            System.Runtime.GCSettings.LatencyMode = oldLatency;
        }
    }

    /// <summary>UTF-8 encodes a StringBuilder's chunks straight into a pooled buffer
    /// (no intermediate string).</summary>
    private static (byte[] Buffer, int Length) Encode(StringBuilder sb, UTF8Encoding utf8, System.Buffers.ArrayPool<byte> pool)
    {
        var buffer = pool.Rent(utf8.GetMaxByteCount(sb.Length));
        var encoder = utf8.GetEncoder();
        int written = 0;
        foreach (var chunk in sb.GetChunks())
            written += encoder.GetBytes(chunk.Span, buffer.AsSpan(written), flush: false);
        written += encoder.GetBytes(ReadOnlySpan<char>.Empty, buffer.AsSpan(written), flush: true);
        return (buffer, written);
    }

    private static long WriteSkeleton(Writer fmt, StringBuilder sb, PlanItem item)
    {
        if (item.Kind == PlanKind.Open)
        {
            fmt.Open(sb, item.Node, item.Path, item.Depth, item.First);
            return 1;
        }
        fmt.Close(sb, item.Node, item.Depth);
        return 0;
    }

    private static long Weight(FileNode n) => n.IsDirectory ? n.FileCount + n.DirCount + 1 : 1;

    private static void BuildPlan(List<PlanItem> plan, FileNode n, string path, int depth, bool first,
        ExportOptions o, long chunkTarget)
    {
        if (Weight(n) <= chunkTarget || !Writer.HasIncludedChildren(n, depth, o))
        {
            plan.Add(new PlanItem(PlanKind.Chunk, n, path, depth, first));
            return;
        }

        plan.Add(new PlanItem(PlanKind.Open, n, path, depth, first));
        bool f = true;
        foreach (var c in n.Children)
        {
            if (!Writer.Included(c, depth + 1, o)) continue;
            BuildPlan(plan, c, Writer.Join(path, c.Name), depth + 1, f, o, chunkTarget);
            f = false;
        }
        plan.Add(new PlanItem(PlanKind.Close, n, path, depth, first));
    }

    private enum PlanKind { Open, Close, Chunk }

    private readonly record struct PlanItem(PlanKind Kind, FileNode Node, string Path, int Depth, bool First);

    // ================================================================ formats

    private abstract class Writer
    {
        protected readonly ExportOptions O;
        protected Writer(ExportOptions o) => O = o;

        public static Writer For(ExportFormat f, ExportOptions o) => f switch
        {
            ExportFormat.Csv => new DelimitedWriter(o, ','),
            ExportFormat.Tsv => new DelimitedWriter(o, '\t'),
            ExportFormat.Json => new JsonWriter(o),
            ExportFormat.Xml => new XmlWriter(o),
            _ => throw new ArgumentOutOfRangeException(nameof(f)),
        };

        public static bool Included(FileNode n, int depth, ExportOptions o) =>
            depth <= o.MaxDepth && n.Size >= o.MinSize && (o.IncludeFiles || n.IsDirectory);

        public static bool HasIncludedChildren(FileNode n, int depth, ExportOptions o)
        {
            if (!n.IsDirectory || depth + 1 > o.MaxDepth) return false;
            foreach (var c in n.Children)
                if (Included(c, depth + 1, o)) return true;
            return false;
        }

        public static string Join(string parent, string name) =>
            parent.EndsWith('\\') ? parent + name : parent + "\\" + name;

        public abstract void Header(StringBuilder sb, FileNode root);
        public abstract void Footer(StringBuilder sb);
        /// <summary>A directory whose included children follow.</summary>
        public abstract void Open(StringBuilder sb, FileNode n, string path, int depth, bool first);
        public abstract void Close(StringBuilder sb, FileNode n, int depth);
        /// <summary>A file, or a directory with no included children.</summary>
        public abstract void Leaf(StringBuilder sb, FileNode n, string path, int depth, bool first);

        /// <summary>Serialises a whole subtree; returns rows written. Iterative so
        /// pathological nesting depth can't overflow a worker's stack.</summary>
        public long Subtree(StringBuilder sb, FileNode root, string rootPath, int rootDepth, bool rootFirst)
        {
            long rows = 0;
            var stack = new Stack<(FileNode Node, string Path, int Depth, bool First, bool Closing)>();
            stack.Push((root, rootPath, rootDepth, rootFirst, false));
            var kids = new List<FileNode>();

            while (stack.Count > 0)
            {
                var (n, path, depth, first, closing) = stack.Pop();
                if (closing)
                {
                    Close(sb, n, depth);
                    continue;
                }

                rows++;
                if (!HasIncludedChildren(n, depth, O))
                {
                    Leaf(sb, n, path, depth, first);
                    continue;
                }

                Open(sb, n, path, depth, first);
                stack.Push((n, path, depth, first, true));
                kids.Clear();
                foreach (var c in n.Children)
                    if (Included(c, depth + 1, O)) kids.Add(c);
                // Push in reverse so children are emitted in order (largest first).
                for (int i = kids.Count - 1; i >= 0; i--)
                    stack.Push((kids[i], Join(path, kids[i].Name), depth + 1, i == 0, false));
            }
            return rows;
        }

        // Local-time conversion is the hot spot of an export (3 dates × millions of rows).
        // UTC offsets only change on hour boundaries, so cache offset per UTC hour.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> OffsetByHour = new();

        protected static string Date(long fileTime)
        {
            if (fileTime <= 0 || fileTime > DateTime.MaxValue.Ticks - 504911232000000000L) return "";
            var utc = DateTime.FromFileTimeUtc(fileTime);
            long offset = OffsetByHour.GetOrAdd(utc.Ticks / TimeSpan.TicksPerHour,
                static (_, u) => TimeZoneInfo.Local.GetUtcOffset(u).Ticks, utc);
            var local = new DateTime(utc.Ticks + offset, DateTimeKind.Unspecified);

            // Fixed-width ISO 8601 without the format-string parser.
            Span<char> b = stackalloc char[19];
            Put(b, 0, local.Year, 4); b[4] = '-';
            Put(b, 5, local.Month, 2); b[7] = '-';
            Put(b, 8, local.Day, 2); b[10] = 'T';
            Put(b, 11, local.Hour, 2); b[13] = ':';
            Put(b, 14, local.Minute, 2); b[16] = ':';
            Put(b, 17, local.Second, 2);
            return new string(b);

            static void Put(Span<char> s, int at, int v, int width)
            {
                for (int i = width - 1; i >= 0; i--) { s[at + i] = (char)('0' + v % 10); v /= 10; }
            }
        }

        protected static string Category(FileNode n) =>
            n.IsDirectory ? "Folder" : FileTypes.LabelOf(FileTypes.Categorise(n));

        protected static double PercentOfParent(FileNode n) =>
            n.Parent is { Size: > 0 } p ? Math.Round(100.0 * n.Size / p.Size, 3) : 100.0;
    }

    private sealed class DelimitedWriter : Writer
    {
        private readonly char _sep;
        public DelimitedWriter(ExportOptions o, char sep) : base(o) => _sep = sep;

        private static readonly string[] Columns =
        {
            "Path", "Name", "Type", "Depth", "Size", "SizeOnDisk", "PercentOfParent", "Files", "Folders",
            "DirectBytes", "Extension", "Category", "Created", "Modified", "Accessed", "Attributes",
        };

        public override void Header(StringBuilder sb, FileNode root) => sb.AppendJoin(_sep, Columns).Append("\r\n");
        public override void Footer(StringBuilder sb) { }
        public override void Open(StringBuilder sb, FileNode n, string path, int depth, bool first) => Row(sb, n, path, depth);
        public override void Close(StringBuilder sb, FileNode n, int depth) { }
        public override void Leaf(StringBuilder sb, FileNode n, string path, int depth, bool first) => Row(sb, n, path, depth);

        private void Row(StringBuilder sb, FileNode n, string path, int depth)
        {
            var inv = CultureInfo.InvariantCulture;
            Field(sb, path).Append(_sep);
            Field(sb, n.Name).Append(_sep);
            sb.Append(n.IsDirectory ? "Folder" : "File").Append(_sep);
            sb.Append(depth).Append(_sep);
            sb.Append(n.Size).Append(_sep);
            sb.Append(n.AllocatedSize).Append(_sep);
            sb.Append(PercentOfParent(n).ToString(inv)).Append(_sep);
            sb.Append(n.FileCount).Append(_sep);
            sb.Append(n.IsDirectory ? n.DirCount : 0).Append(_sep);
            sb.Append(n.IsDirectory ? n.DirectBytes : n.Size).Append(_sep);
            Field(sb, n.Extension).Append(_sep);
            Field(sb, Category(n)).Append(_sep);
            sb.Append(Date(n.CreationFileTime)).Append(_sep);
            sb.Append(Date(n.LastWriteFileTime)).Append(_sep);
            sb.Append(Date(n.LastAccessFileTime)).Append(_sep);
            sb.Append(FileAttributesText.Codes(n.Attributes)).Append("\r\n");
        }

        private StringBuilder Field(StringBuilder sb, string s)
        {
            bool quote = s.IndexOf(_sep) >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0
                         || (s.Length > 0 && (s[0] is '=' or '+' or '-' or '@'));   // avoid spreadsheet formula injection
            if (!quote) return sb.Append(s);
            sb.Append('"');
            if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@') sb.Append('\'');
            foreach (char ch in s)
            {
                if (ch == '"') sb.Append('"');
                sb.Append(ch);
            }
            return sb.Append('"');
        }
    }

    private sealed class JsonWriter : Writer
    {
        public JsonWriter(ExportOptions o) : base(o) { }

        public override void Header(StringBuilder sb, FileNode root)
        {
            sb.Append("{\"generator\":\"OverByte\",\"exported\":\"")
              .Append(DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture))
              .Append("\",\"rootPath\":");
            Str(sb, root.FullPath);
            sb.Append(",\"options\":{\"includeFiles\":").Append(O.IncludeFiles ? "true" : "false")
              .Append(",\"maxDepth\":").Append(O.MaxDepth == int.MaxValue ? "null" : O.MaxDepth.ToString(CultureInfo.InvariantCulture))
              .Append(",\"minSize\":").Append(O.MinSize).Append("},\n\"root\":");
        }

        public override void Footer(StringBuilder sb) => sb.Append("}\n");

        public override void Open(StringBuilder sb, FileNode n, string path, int depth, bool first)
        {
            Fields(sb, n, depth, first);
            sb.Append(",\"children\":[");
        }

        public override void Close(StringBuilder sb, FileNode n, int depth) => sb.Append("]}");

        public override void Leaf(StringBuilder sb, FileNode n, string path, int depth, bool first)
        {
            Fields(sb, n, depth, first);
            sb.Append('}');
        }

        private static void Fields(StringBuilder sb, FileNode n, int depth, bool first)
        {
            if (!first && depth > 0) sb.Append(',');
            sb.Append('\n').Append("{\"name\":");
            Str(sb, n.Name);
            sb.Append(",\"type\":\"").Append(n.IsDirectory ? "folder" : "file").Append('"');
            sb.Append(",\"size\":").Append(n.Size);
            sb.Append(",\"sizeOnDisk\":").Append(n.AllocatedSize);
            if (n.IsDirectory)
            {
                sb.Append(",\"files\":").Append(n.FileCount);
                sb.Append(",\"folders\":").Append(n.DirCount);
                sb.Append(",\"directBytes\":").Append(n.DirectBytes);
                if (n.AccessDenied) sb.Append(",\"accessDenied\":true");
            }
            else
            {
                sb.Append(",\"category\":");
                Str(sb, Category(n));
            }
            sb.Append(",\"created\":\"").Append(Date(n.CreationFileTime)).Append('"');
            sb.Append(",\"modified\":\"").Append(Date(n.LastWriteFileTime)).Append('"');
            sb.Append(",\"accessed\":\"").Append(Date(n.LastAccessFileTime)).Append('"');
            sb.Append(",\"attributes\":\"").Append(FileAttributesText.Codes(n.Attributes)).Append('"');
        }

        private static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20 || char.IsSurrogate(ch))
                            sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
        }
    }

    private sealed class XmlWriter : Writer
    {
        public XmlWriter(ExportOptions o) : base(o) { }

        public override void Header(StringBuilder sb, FileNode root)
        {
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<overbyte exported=\"")
              .Append(DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture))
              .Append("\" rootPath=\"");
            Attr(sb, root.FullPath);
            sb.Append("\">");
        }

        public override void Footer(StringBuilder sb) => sb.Append("\n</overbyte>\n");

        public override void Open(StringBuilder sb, FileNode n, string path, int depth, bool first)
        {
            Element(sb, n, depth);
            sb.Append('>');
        }

        public override void Close(StringBuilder sb, FileNode n, int depth) =>
            sb.Append('\n').Append(' ', Math.Min(depth, 64)).Append("</folder>");

        public override void Leaf(StringBuilder sb, FileNode n, string path, int depth, bool first)
        {
            Element(sb, n, depth);
            sb.Append("/>");
        }

        private static void Element(StringBuilder sb, FileNode n, int depth)
        {
            sb.Append('\n').Append(' ', Math.Min(depth, 64)).Append(n.IsDirectory ? "<folder" : "<file");
            sb.Append(" name=\"");
            Attr(sb, n.Name);
            sb.Append("\" size=\"").Append(n.Size).Append("\" sizeOnDisk=\"").Append(n.AllocatedSize).Append('"');
            if (n.IsDirectory)
            {
                sb.Append(" files=\"").Append(n.FileCount).Append("\" folders=\"").Append(n.DirCount)
                  .Append("\" directBytes=\"").Append(n.DirectBytes).Append('"');
                if (n.AccessDenied) sb.Append(" accessDenied=\"true\"");
            }
            else
            {
                sb.Append(" category=\"");
                Attr(sb, Category(n));
                sb.Append('"');
            }
            sb.Append(" created=\"").Append(Date(n.CreationFileTime))
              .Append("\" modified=\"").Append(Date(n.LastWriteFileTime))
              .Append("\" accessed=\"").Append(Date(n.LastAccessFileTime))
              .Append("\" attributes=\"").Append(FileAttributesText.Codes(n.Attributes)).Append('"');
        }

        private static void Attr(StringBuilder sb, string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                switch (ch)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    default:
                        if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            sb.Append(ch).Append(s[++i]);
                        }
                        else if ((ch < 0x20 && ch is not ('\t' or '\n' or '\r')) || char.IsSurrogate(ch) || ch is '￾' or '￿')
                        {
                            sb.Append('�');   // not representable in XML 1.0
                        }
                        else sb.Append(ch);
                        break;
                }
            }
        }
    }
}
