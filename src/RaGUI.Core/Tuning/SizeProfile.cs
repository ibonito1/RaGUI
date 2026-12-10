using System;
using System.Collections.Generic;
using System.Linq;

namespace RaGUI.Core.Tuning;

public enum SizeMix
{
    /// <summary>Mostly big files (videos, images, archives): bandwidth-bound.</summary>
    Large,
    /// <summary>Many small files (source trees, photos of documents): per-file overhead bound.</summary>
    Small,
    Mixed,
}

/// <summary>What the job looks like: how many files, how big, how the bytes are distributed.</summary>
public sealed class SizeProfile
{
    public const long LargeFile = 256L << 20;

    public long FileCount { get; init; }
    public long TotalBytes { get; init; }
    public long MedianSize { get; init; }
    public long P90Size { get; init; }
    public long LargestFile { get; init; }
    /// <summary>Share of bytes that sit in files ≥ 256 MB.</summary>
    public double LargeFileByteShare { get; init; }

    public SizeMix Mix =>
        LargeFileByteShare >= 0.6 ? SizeMix.Large :
        FileCount >= 2000 && MedianSize < 512 * 1024 ? SizeMix.Small :
        SizeMix.Mixed;

    public static SizeProfile From(IEnumerable<long> sizes)
    {
        var s = sizes.Where(x => x >= 0).OrderBy(x => x).ToArray();
        if (s.Length == 0) return new SizeProfile();
        long total = s.Sum();
        long large = s.Where(x => x >= LargeFile).Sum();
        return new SizeProfile
        {
            FileCount = s.Length,
            TotalBytes = total,
            MedianSize = s[s.Length / 2],
            P90Size = s[(int)Math.Min(s.Length - 1, Math.Floor(s.Length * 0.9))],
            LargestFile = s[s.Length - 1],
            LargeFileByteShare = total > 0 ? (double)large / total : 0,
        };
    }

    public override string ToString() =>
        $"{FileCount} files, {TotalBytes} B, median {MedianSize} B, large share {LargeFileByteShare:P0} ({Mix})";
}
