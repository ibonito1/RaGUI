using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace RaGUI.Core.Preview;

/// <summary>
/// Answers "does this path exist, and what are its size and time?" by listing each folder once,
/// instead of asking for every file. On a network share that is one request per folder rather than
/// one per file: tens of thousands of files go from minutes to seconds.
/// </summary>
internal sealed class DirIndex
{
    internal readonly struct Item
    {
        public Item(bool isDir, long size, DateTime timeUtc) { IsDir = isDir; Size = size; TimeUtc = timeUtc; }
        public bool IsDir { get; }
        public long Size { get; }
        public DateTime TimeUtc { get; }
    }

    private readonly string _root;
    private readonly ConcurrentDictionary<string, Lazy<Dictionary<string, Item>?>> _dirs = new(StringComparer.OrdinalIgnoreCase);
    private int _read;

    /// <param name="root">Folders below it are checked through their parent first, so a missing subtree costs one lookup.</param>
    public DirIndex(string root) => _root = root.TrimEnd('\\');

    /// <summary>Folders actually listed so far.</summary>
    public int FoldersRead => Volatile.Read(ref _read);

    public bool TryGet(string fullPath, out Item item)
    {
        item = default;
        var dir = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        if (dir is null || name.Length == 0) return false;
        return Folder(dir) is { } map && map.TryGetValue(name, out item);
    }

    public bool FileExists(string path, out Item item) => TryGet(path, out item) && !item.IsDir;
    public bool DirExists(string path) => TryGet(path.TrimEnd('\\'), out var i) && i.IsDir;

    /// <summary>Lists a folder (once); null when it doesn't exist or can't be read.</summary>
    public Dictionary<string, Item>? Folder(string dir)
    {
        dir = dir.TrimEnd('\\');
        if (dir.Length == 2 && dir[1] == ':') dir += "\\";
        return _dirs.GetOrAdd(dir, d => new Lazy<Dictionary<string, Item>?>(() => Load(d), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private Dictionary<string, Item>? Load(string dir)
    {
        // Below the root, a folder the parent doesn't list can't exist: no need to ask the server.
        if (dir.Length > _root.Length && dir.StartsWith(_root + "\\", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(dir) is { } parent)
        {
            var p = Folder(parent);
            if (p is null || !p.TryGetValue(Path.GetFileName(dir), out var self) || !self.IsDir) return null;
        }
        try
        {
            var map = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
            // Entries from an enumeration carry the find data: reading Length/LastWriteTime asks nothing more.
            foreach (var fsi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                map[fsi.Name] = new Item(isDir, isDir ? 0 : ((FileInfo)fsi).Length, fsi.LastWriteTimeUtc);
            }
            Interlocked.Increment(ref _read);
            return map;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
