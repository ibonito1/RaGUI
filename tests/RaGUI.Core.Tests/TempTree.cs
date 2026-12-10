using System;
using System.IO;

namespace RaGUI.Core.Tests;

/// <summary>A throwaway source/target pair under %TEMP%.</summary>
public sealed class TempTree : IDisposable
{
    public TempTree(string name = "t")
    {
        Root = Path.Combine(Path.GetTempPath(), "ragui-tests", $"{name}-{Guid.NewGuid():N}");
        Source = Path.Combine(Root, "src");
        Target = Path.Combine(Root, "dst with space");
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Target);
    }

    public string Root { get; }
    public string Source { get; }
    public string Target { get; }
    public string LogPath(string n = "run") => Path.Combine(Root, n + ".log");

    public string Src(string rel) => Path.Combine(Source, rel);
    public string Dst(string rel) => Path.Combine(Target, rel);

    public static void Write(string path, string content, DateTime? time = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (time is { } t) File.SetLastWriteTime(path, t);
    }

    public static void WriteBytes(string path, long size, int seed = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var rnd = new Random(seed);
        var buf = new byte[1 << 20];
        rnd.NextBytes(buf);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        long left = size;
        while (left > 0)
        {
            int n = (int)Math.Min(buf.Length, left);
            fs.Write(buf, 0, n);
            left -= n;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (Exception) { }
    }
}
