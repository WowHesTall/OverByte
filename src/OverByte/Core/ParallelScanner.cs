using System.Collections.Concurrent;
using System.Diagnostics;
using static OverByte.Core.NativeMethods;

namespace OverByte.Core;

public sealed record ScanResult(
    FileNode Root,
    TimeSpan Elapsed,
    bool Cancelled,
    long Files,
    long Directories,
    long Bytes,
    long Errors,
    int Threads);

/// <summary>
/// Multi-core directory tree scanner.
///
/// Design:
///  * N dedicated worker threads pull directories from a work-stealing pool
///    (<see cref="ConcurrentBag{T}"/>: each thread pushes/pops its own LIFO list
///    and steals from others when idle, so traversal stays depth-first locally
///    while load spreads across cores).
///  * Sizes are aggregated bottom-up *during* the scan: every directory keeps a
///    pending counter (subdirectories + itself). When a directory and all of its
///    subdirectories are done, the last thread to finish totals it, sorts its
///    children, and signals the parent. No second pass over the tree is needed.
///  * Progress counters are updated once per directory, not per file, to keep
///    shared cache lines quiet.
/// </summary>
public sealed class ParallelScanner
{
    private readonly ConcurrentBag<FileNode> _work = new();
    private readonly SemaphoreSlim _available = new(0);

    private long _files, _dirs, _bytes, _errors, _outstanding;
    private volatile bool _done;
    private volatile string _currentPath = string.Empty;
    private int _threads;
    private long _cluster = 4096;
    private int _started;
    private CancellationToken _ct;

    public long Files => Interlocked.Read(ref _files);
    public long Directories => Interlocked.Read(ref _dirs);
    public long Bytes => Interlocked.Read(ref _bytes);
    public long Errors => Interlocked.Read(ref _errors);
    public string CurrentPath => _currentPath;

    public Task<ScanResult> ScanAsync(string path, int threads, CancellationToken ct = default) =>
        Task.Factory.StartNew(() => Scan(path, threads, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public ScanResult Scan(string path, int threads, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A ParallelScanner instance can only be used once.");

        _threads = Math.Clamp(threads, 1, 256);
        _ct = ct;

        var root = new FileNode(NormalizeRoot(path), null, isDirectory: true);
        _cluster = ClusterSize(root.Name);
        try
        {
            var info = new DirectoryInfo(root.Name);
            root.Attributes = (uint)info.Attributes;
            root.CreationFileTime = info.CreationTimeUtc.ToFileTimeUtc();
            root.LastWriteFileTime = info.LastWriteTimeUtc.ToFileTimeUtc();
            root.LastAccessFileTime = info.LastAccessTimeUtc.ToFileTimeUtc();
        }
        catch { /* root metadata is best-effort */ }
        var sw = Stopwatch.StartNew();

        _outstanding = 1;
        _work.Add(root);
        _available.Release();

        var workers = new Thread[_threads];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = new Thread(WorkerLoop, maxStackSize: 256 * 1024)
            {
                IsBackground = true,
                Name = $"OverByte scan worker {i}",
            };
            workers[i].Start();
        }
        foreach (var w in workers) w.Join();
        sw.Stop();

        return new ScanResult(root, sw.Elapsed, ct.IsCancellationRequested,
            Files, Directories, Bytes, Errors, _threads);
    }

    /// <summary>"D:\Data\" → "D:\Data"; roots such as "C:\" are kept intact.</summary>
    public static string NormalizeRoot(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private void WorkerLoop()
    {
        var children = new List<FileNode>(256);
        var subdirs = new List<FileNode>(64);
        int sinceReport = 0;

        while (true)
        {
            _available.Wait();
            if (_done) return;

            // A permit guarantees an item exists; ConcurrentBag can still miss it
            // transiently while another thread is mid-steal, so retry briefly.
            FileNode? dir;
            var spin = new SpinWait();
            while (!_work.TryTake(out dir)) spin.SpinOnce();

            if (_ct.IsCancellationRequested)
            {
                // Drain quickly but keep the tree consistent.
                dir.Pending = 1;
                Complete(dir);
            }
            else
            {
                ProcessDirectory(dir, children, subdirs, ref sinceReport);
            }

            if (Interlocked.Decrement(ref _outstanding) == 0)
            {
                _done = true;
                _available.Release(_threads);
                return;
            }
        }
    }

    private unsafe void ProcessDirectory(FileNode dir, List<FileNode> children, List<FileNode> subdirs, ref int sinceReport)
    {
        children.Clear();
        subdirs.Clear();
        long fileBytes = 0;
        long allocBytes = 0;
        long cluster = _cluster;
        int fileCount = 0;

        string path = dir.FullPath;
        if (++sinceReport >= 32)
        {
            sinceReport = 0;
            _currentPath = path;
        }

        try
        {
            string search = ToExtendedPath(path) + (path.EndsWith('\\') ? "*" : "\\*");
            WIN32_FIND_DATAW fd;
            IntPtr h = FindFirstFileExW(search, FindExInfoBasic, &fd, FindExSearchNameMatch,
                IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);

            if (h == INVALID_HANDLE_VALUE)
            {
                dir.AccessDenied = true;
                Interlocked.Increment(ref _errors);
            }
            else
            {
                try
                {
                    do
                    {
                        char* n = fd.cFileName;
                        if (n[0] == '.' && (n[1] == '\0' || (n[1] == '.' && n[2] == '\0')))
                            continue;

                        uint attr = fd.dwFileAttributes;
                        long lastWrite = ((long)fd.ftLastWriteTimeHigh << 32) | fd.ftLastWriteTimeLow;
                        long created = ((long)fd.ftCreationTimeHigh << 32) | fd.ftCreationTimeLow;
                        long accessed = ((long)fd.ftLastAccessTimeHigh << 32) | fd.ftLastAccessTimeLow;

                        if ((attr & FILE_ATTRIBUTE_DIRECTORY) != 0)
                        {
                            // Junctions / symlinked dirs: don't follow (avoids cycles
                            // and double counting, e.g. "Documents and Settings").
                            if ((attr & FILE_ATTRIBUTE_REPARSE_POINT) != 0) continue;

                            var child = new FileNode(new string(n), dir, isDirectory: true)
                            {
                                LastWriteFileTime = lastWrite,
                                CreationFileTime = created,
                                LastAccessFileTime = accessed,
                                Attributes = attr,
                            };
                            children.Add(child);
                            subdirs.Add(child);
                        }
                        else
                        {
                            long size = ((long)fd.nFileSizeHigh << 32) | fd.nFileSizeLow;
                            // Size on disk estimate: whole clusters; cloud-only placeholders use none.
                            long alloc = size == 0 || (attr & FileAttributesText.CloudOnlyMask) != 0
                                ? 0
                                : (size + cluster - 1) / cluster * cluster;
                            children.Add(new FileNode(new string(n), dir, isDirectory: false)
                            {
                                Size = size,
                                FileCount = 1,
                                LastWriteFileTime = lastWrite,
                                CreationFileTime = created,
                                LastAccessFileTime = accessed,
                                Attributes = attr,
                                AllocatedSize = alloc,
                            });
                            fileBytes += size;
                            allocBytes += alloc;
                            fileCount++;
                        }
                    } while (FindNextFileW(h, &fd));
                }
                finally
                {
                    FindClose(h);
                }
            }
        }
        catch (Exception)
        {
            // Out of memory, path too long for even \\?\ etc. Keep what we have.
            dir.AccessDenied = true;
            Interlocked.Increment(ref _errors);
        }

        dir.Children = children.Count == 0 ? FileNode.NoChildren : children.ToArray();
        dir.LocalFileBytes = fileBytes;
        dir.LocalFileCount = fileCount;
        dir.LocalAllocBytes = allocBytes;
        dir.Pending = subdirs.Count + 1;   // +1 = this directory itself

        Interlocked.Increment(ref _dirs);
        if (fileCount > 0)
        {
            Interlocked.Add(ref _files, fileCount);
            Interlocked.Add(ref _bytes, fileBytes);
        }

        if (subdirs.Count > 0)
        {
            Interlocked.Add(ref _outstanding, subdirs.Count);
            foreach (var s in subdirs) _work.Add(s);
            _available.Release(subdirs.Count);
        }

        Complete(dir);
    }

    /// <summary>
    /// Signals that one unit of work under <paramref name="node"/> finished. The last
    /// signal finalises the directory and propagates up the tree.
    /// </summary>
    private static void Complete(FileNode? node)
    {
        while (node != null)
        {
            if (Interlocked.Decrement(ref node.Pending) != 0) return;
            Finalise(node);
            node = node.Parent;
        }
    }

    private static readonly Comparison<FileNode> BySizeDescending = (a, b) => b.Size.CompareTo(a.Size);

    private static void Finalise(FileNode dir)
    {
        long size = dir.LocalFileBytes;
        long files = dir.LocalFileCount;
        long dirs = 0;
        long alloc = dir.LocalAllocBytes;

        var children = dir.Children;
        foreach (var c in children)
        {
            if (!c.IsDirectory) continue;
            size += c.Size;
            files += c.FileCount;
            dirs += c.DirCount + 1;
            alloc += c.AllocatedSize;
        }

        dir.Size = size;
        dir.FileCount = files;
        dir.DirCount = dirs;
        dir.AllocatedSize = alloc;
        if (children.Length > 1) Array.Sort(children, BySizeDescending);
    }
}
