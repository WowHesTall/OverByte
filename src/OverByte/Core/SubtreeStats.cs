namespace OverByte.Core;

/// <summary>
/// Aggregate statistics for a subtree — bytes/count per file category, the largest
/// files, and the folders holding the most data directly — computed in one parallel
/// pass. The tree is split into a frontier of directories (breadth-first, until there
/// are several per core), each walked on its own core with thread-local accumulators
/// that are merged at the end.
/// </summary>
public sealed class SubtreeStats
{
    private static readonly int CategoryCount = Enum.GetValues<FileCategory>().Length;

    public long[] BytesByCategory { get; } = new long[CategoryCount];
    public long[] FilesByCategory { get; } = new long[CategoryCount];
    public IReadOnlyList<FileNode> LargestFiles { get; private set; } = Array.Empty<FileNode>();

    /// <summary>Folders ranked by bytes in files directly inside them (not subfolders):
    /// finds the deep "cache" or "logs" folder actually holding the data.</summary>
    public IReadOnlyList<FileNode> HeaviestFolders { get; private set; } = Array.Empty<FileNode>();

    public static SubtreeStats Compute(FileNode root, int topN, CancellationToken ct)
    {
        var result = new SubtreeStats();
        if (!root.IsDirectory)
        {
            var c = FileTypes.Categorise(root);
            result.BytesByCategory[(int)c] = root.Size;
            result.FilesByCategory[(int)c] = 1;
            result.LargestFiles = new[] { root };
            return result;
        }

        var main = new Accumulator(topN);

        // Breadth-first until there are enough independent subtrees.
        var frontier = new List<FileNode> { root };
        int target = Environment.ProcessorCount * 8;
        while (frontier.Count > 0 && frontier.Count < target)
        {
            var next = new List<FileNode>();
            foreach (var d in frontier)
            {
                main.AddDir(d);
                foreach (var c in d.Children)
                    if (c.IsDirectory) next.Add(c); else main.AddFile(c);
            }
            frontier = next;
        }

        var gate = new object();
        Parallel.ForEach(frontier,
            new ParallelOptions { CancellationToken = ct },
            () => new Accumulator(topN),
            (dir, _, acc) => { acc.Walk(dir); return acc; },
            acc => { lock (gate) main.Merge(acc); });

        ct.ThrowIfCancellationRequested();
        Array.Copy(main.Bytes, result.BytesByCategory, CategoryCount);
        Array.Copy(main.Files, result.FilesByCategory, CategoryCount);
        result.LargestFiles = Accumulator.Sorted(main.TopFiles, f => f.Size);
        result.HeaviestFolders = Accumulator.Sorted(main.TopDirs, d => d.DirectBytes);
        return result;
    }

    private sealed class Accumulator
    {
        public readonly long[] Bytes = new long[CategoryCount];
        public readonly long[] Files = new long[CategoryCount];
        public readonly PriorityQueue<FileNode, long> TopFiles = new();   // min-heaps of the N largest
        public readonly PriorityQueue<FileNode, long> TopDirs = new();
        private readonly int _n;

        public Accumulator(int n) => _n = n;

        public void AddFile(FileNode f)
        {
            int c = (int)FileTypes.Categorise(f);
            Bytes[c] += f.Size;
            Files[c]++;
            Offer(TopFiles, f, f.Size);
        }

        public void AddDir(FileNode d)
        {
            if (d.DirectBytes > 0) Offer(TopDirs, d, d.DirectBytes);
        }

        private void Offer(PriorityQueue<FileNode, long> heap, FileNode n, long key)
        {
            if (_n <= 0) return;
            if (heap.Count < _n) heap.Enqueue(n, key);
            else if (heap.TryPeek(out _, out long min) && key > min) heap.EnqueueDequeue(n, key);
        }

        public void Walk(FileNode dir)
        {
            var stack = new Stack<FileNode>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                var d = stack.Pop();
                AddDir(d);
                foreach (var c in d.Children)
                    if (c.IsDirectory) stack.Push(c); else AddFile(c);
            }
        }

        public void Merge(Accumulator other)
        {
            for (int i = 0; i < CategoryCount; i++)
            {
                Bytes[i] += other.Bytes[i];
                Files[i] += other.Files[i];
            }
            foreach (var (f, k) in other.TopFiles.UnorderedItems) Offer(TopFiles, f, k);
            foreach (var (d, k) in other.TopDirs.UnorderedItems) Offer(TopDirs, d, k);
        }

        public static List<FileNode> Sorted(PriorityQueue<FileNode, long> heap, Func<FileNode, long> key)
        {
            var list = heap.UnorderedItems.Select(t => t.Element).ToList();
            list.Sort((a, b) => key(b).CompareTo(key(a)));
            return list;
        }
    }
}
