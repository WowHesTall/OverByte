using System.Text;

namespace OverByte.Core;

/// <summary>
/// One file or directory in a scanned tree. The tree is built concurrently by
/// <see cref="ParallelScanner"/> and is immutable once the scan finishes.
/// </summary>
public sealed class FileNode
{
    internal static readonly FileNode[] NoChildren = Array.Empty<FileNode>();

    public FileNode(string name, FileNode? parent, bool isDirectory)
    {
        Name = name;
        Parent = parent;
        IsDirectory = isDirectory;
    }

    public string Name { get; }
    public FileNode? Parent { get; }
    public bool IsDirectory { get; }

    /// <summary>Logical size in bytes (for directories: total of everything beneath).</summary>
    public long Size { get; internal set; }

    /// <summary>Number of files beneath this directory (1 for a file).</summary>
    public long FileCount { get; internal set; }

    /// <summary>Number of directories beneath this directory (excluding itself).</summary>
    public long DirCount { get; internal set; }

    /// <summary>Last write time as a Win32 FILETIME (UTC ticks since 1601).</summary>
    public long LastWriteFileTime { get; internal set; }

    /// <summary>Creation time as a Win32 FILETIME.</summary>
    public long CreationFileTime { get; internal set; }

    /// <summary>Last access time as a Win32 FILETIME (may be disabled/coarse on NTFS).</summary>
    public long LastAccessFileTime { get; internal set; }

    /// <summary>Win32 file attributes, as returned by the directory enumeration.</summary>
    public uint Attributes { get; internal set; }

    /// <summary>Estimated size on disk: logical size rounded up to the volume's cluster
    /// size; 0 for cloud-only / offline placeholders. Aggregated for directories.</summary>
    public long AllocatedSize { get; internal set; }

    /// <summary>Bytes in files directly inside this directory (not in subfolders).</summary>
    public long DirectBytes => LocalFileBytes;

    /// <summary>Number of files directly inside this directory.</summary>
    public int DirectFileCount => LocalFileCount;

    public DateTime? CreationTime => FromFileTime(CreationFileTime);
    public DateTime? LastAccessTime => FromFileTime(LastAccessFileTime);

    private static DateTime? FromFileTime(long ft) =>
        ft > 0 ? DateTime.FromFileTimeUtc(ft).ToLocalTime() : null;

    /// <summary>Children sorted by size, largest first.</summary>
    public FileNode[] Children { get; internal set; } = NoChildren;

    /// <summary>True if this directory could not be enumerated (usually access denied).</summary>
    public bool AccessDenied { get; internal set; }

    // ---- scan bookkeeping (only touched by the scanner) ----
    internal int Pending;
    internal long LocalFileBytes;
    internal int LocalFileCount;
    internal long LocalAllocBytes;
    internal byte CategoryCache;   // 0 = not yet computed, otherwise (FileCategory + 1)

    public DateTime? LastWriteTime =>
        LastWriteFileTime > 0 ? DateTime.FromFileTimeUtc(LastWriteFileTime).ToLocalTime() : null;

    public int Depth
    {
        get
        {
            int d = 0;
            for (var n = Parent; n != null; n = n.Parent) d++;
            return d;
        }
    }

    public FileNode Root
    {
        get
        {
            var n = this;
            while (n.Parent != null) n = n.Parent;
            return n;
        }
    }

    public string FullPath
    {
        get
        {
            if (Parent == null) return Name;

            // Collect the chain without recursion; trees can be very deep.
            var chain = new List<string>(16);
            for (var n = this; n != null; n = n.Parent) chain.Add(n.Name);

            var sb = new StringBuilder(256);
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                if (sb.Length > 0 && sb[^1] != '\\') sb.Append('\\');
                sb.Append(chain[i]);
            }
            return sb.ToString();
        }
    }

    public string Extension
    {
        get
        {
            if (IsDirectory) return string.Empty;
            int dot = Name.LastIndexOf('.');
            return dot <= 0 || dot == Name.Length - 1 ? string.Empty : Name[(dot + 1)..].ToLowerInvariant();
        }
    }

    public bool IsAncestorOf(FileNode other)
    {
        for (var n = other.Parent; n != null; n = n.Parent)
            if (ReferenceEquals(n, this)) return true;
        return false;
    }

    public override string ToString() => $"{Name} ({Format.Size(Size)})";
}
