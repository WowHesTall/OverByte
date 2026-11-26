using System.Text;

namespace OverByte.Core;

/// <summary>Human-readable and compact renderings of Win32 file attributes.</summary>
public static class FileAttributesText
{
    public const uint ReadOnly = 0x1, Hidden = 0x2, System = 0x4, Directory = 0x10, Archive = 0x20,
        Sparse = 0x200, Reparse = 0x400, Compressed = 0x800, Offline = 0x1000, NotIndexed = 0x2000,
        Encrypted = 0x4000, Integrity = 0x8000, RecallOnOpen = 0x40000, Pinned = 0x80000,
        Unpinned = 0x100000, RecallOnDataAccess = 0x400000;

    public const uint CloudOnlyMask = Offline | RecallOnOpen | RecallOnDataAccess;

    private static readonly (uint Flag, char Code, string Name)[] Table =
    {
        (ReadOnly, 'R', "Read-only"),
        (Hidden, 'H', "Hidden"),
        (System, 'S', "System"),
        (Archive, 'A', "Archive"),
        (Compressed, 'C', "Compressed"),
        (Encrypted, 'E', "Encrypted"),
        (Sparse, 'P', "Sparse"),
        (Reparse, 'L', "Reparse point"),
        (Offline, 'O', "Offline"),
        (RecallOnDataAccess, 'U', "Cloud-only"),
        (RecallOnOpen, 'U', "Cloud-only"),
        (Pinned, 'K', "Always keep on device"),
        (NotIndexed, 'I', "Not content-indexed"),
        (Integrity, 'V', "Integrity stream"),
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, string> CodeCache = new();

    /// <summary>attrib.exe-style codes, e.g. "RHSA". Cached: only a few dozen distinct
    /// attribute combinations occur in practice.</summary>
    public static string Codes(uint attr) => CodeCache.GetOrAdd(attr & ~Directory, static a =>
    {
        var sb = new StringBuilder(8);
        foreach (var (flag, code, _) in Table)
            if ((a & flag) != 0 && sb.ToString().IndexOf(code) < 0) sb.Append(code);
        return sb.ToString();
    });

    public static string Names(uint attr)
    {
        var names = new List<string>();
        foreach (var (flag, _, name) in Table)
            if ((attr & flag) != 0 && !names.Contains(name)) names.Add(name);
        return names.Count == 0 ? "Normal" : string.Join(", ", names);
    }
}
