using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Run;

namespace RaGUI.Core.Preview;

public enum ChangeKind
{
    /// <summary>File doesn't exist in the target yet.</summary>
    New,
    /// <summary>Target has an older or different version; it will be overwritten.</summary>
    Update,
    /// <summary>Target has a NEWER version that will be overwritten with an older one.</summary>
    OverwriteNewer,
    /// <summary>Exists only in the target and will be deleted (/MIR, /PURGE).</summary>
    Delete,
    /// <summary>Exists only in the target; left alone.</summary>
    ExtraKept,
    NewFolder,
    DeleteFolder,
}

public sealed class PlannedChange
{
    public ChangeKind Kind { get; internal set; }
    public string RelativePath { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public long Size { get; init; }
    public DateTime? SourceTime { get; init; }
    public DateTime? TargetTime { get; init; }
    /// <summary>Size of the existing target file, if there is one.</summary>
    public long? TargetSize { get; init; }
    /// <summary>Same size, and the times differ by 2 s at most: only a coarse timestamp on one side makes robocopy copy it.</summary>
    public bool OnlyTimeRounding => Kind == ChangeKind.Update && TargetSize == Size && SourceTime is { } s && TargetTime is { } t
                                    && s != t && Math.Abs((s - t).TotalSeconds) <= 2;
    /// <summary>Robocopy's own (translated) label, for reference.</summary>
    public string RobocopyLabel { get; init; } = "";
    /// <summary>The target file is a leftover of an interrupted copy; it gets copied again.</summary>
    public bool Unfinished { get; internal set; }
    public bool IsFolder => Kind is ChangeKind.NewFolder or ChangeKind.DeleteFolder;
}

public sealed class PreviewResult
{
    public RoboCommand Command { get; init; } = new();
    public List<PlannedChange> Changes { get; } = new();
    public ExitCode ExitCode { get; set; }
    public List<ErrorInfo> Errors { get; } = new();
    public TimeSpan Duration { get; set; }
    public string LogPath { get; set; } = "";

    public int Count(ChangeKind k) => Changes.Count(c => c.Kind == k);
    public long Bytes(ChangeKind k) => Changes.Where(c => c.Kind == k).Sum(c => c.Size);

    /// <summary>Files that will actually be written to the target.</summary>
    public IEnumerable<PlannedChange> Copies => Changes.Where(c => c.Kind is ChangeKind.New or ChangeKind.Update or ChangeKind.OverwriteNewer);
    public long BytesToCopy => Copies.Sum(c => c.Size);
    public long FilesToCopy => Copies.LongCount();
    public long FilesToDelete => Changes.LongCount(c => c.Kind == ChangeKind.Delete);
    public long FoldersToDelete => Changes.LongCount(c => c.Kind == ChangeKind.DeleteFolder);
    public long BytesToDelete => Bytes(ChangeKind.Delete);
    /// <summary>Bytes of target files that get replaced (they free space when overwritten).</summary>
    public long BytesReplaced { get; set; }
    public int UnfinishedCount => Changes.Count(c => c.Unfinished);

    /// <summary>"Newer" target files written while an earlier copy was interrupted are leftovers, not newer versions.</summary>
    public void MarkUnfinished(Func<string, DateTime, bool> writtenByInterruptedRun)
    {
        foreach (var c in Changes)
            if (c.Kind == ChangeKind.OverwriteNewer && c.TargetTime is { } t && writtenByInterruptedRun(c.TargetPath, t))
            {
                c.Kind = ChangeKind.Update;
                c.Unfinished = true;
            }
    }
}

/// <summary>
/// Runs robocopy /L with the user's options and classifies every listed path ourselves by looking at the target.
/// That way the preview never depends on robocopy's translated labels.
/// </summary>
public static class DryRun
{
    public static async Task<PreviewResult> RunAsync(RoboCommand command, string logPath, CancellationToken ct = default, IProgress<string>? progress = null)
    {
        var entries = new List<LogEntry>();
        var started = DateTime.UtcNow;
        using var run = RoboRun.Start(new RunRequest { Command = command, ListOnly = true, LogPath = logPath }, e =>
        {
            if (e.Kind is LogEntryKind.File or LogEntryKind.Directory)
                lock (entries) entries.Add(e);
        });
        using (ct.Register(run.Cancel))
        using (new Timer(_ =>
               {
                   int n; lock (entries) n = entries.Count;
                   if (n > 0) progress?.Report($"Robocopy is comparing… {n:N0} differences so far");
               }, null, 400, 400))
        {
            var exit = await run.Completion.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            List<LogEntry> list;
            lock (entries) list = new List<LogEntry>(entries);
            var result = await Task.Run(() => Classify(command, list, ct, progress), ct).ConfigureAwait(false);
            result.ExitCode = exit;
            result.Errors.AddRange(run.Errors);
            result.Duration = DateTime.UtcNow - started;
            result.LogPath = logPath;
            return result;
        }
    }

    public static PreviewResult Classify(RoboCommand command, IEnumerable<LogEntry> entries,
                                         CancellationToken ct = default, IProgress<string>? progress = null)
    {
        var src = RoboCommand.FullDir(command.Source);
        var dst = RoboCommand.FullDir(command.Target);
        var srcPrefix = WithSlash(src);
        var dstPrefix = WithSlash(dst);
        var list = entries as IReadOnlyList<LogEntry> ?? entries.ToList();
        var srcIndex = new DirIndex(src);
        var dstIndex = new DirIndex(dst);
        Prefetch(list, src, srcPrefix, dst, dstPrefix, srcIndex, dstIndex, ct, progress);
        bool purge = command.Options.DeletesInTarget;
        var result = new PreviewResult { Command = command };
        long replaced = 0;

        foreach (var e in list)
        {
            bool underSrc = e.Path.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase) || PathEq(e.Path, src);
            bool underDst = e.Path.StartsWith(dstPrefix, StringComparison.OrdinalIgnoreCase) || PathEq(e.Path, dst);

            if (e.Kind == LogEntryKind.Directory)
            {
                if (e.IsExtra && underDst)
                {
                    var rel = Rel(e.Path, dstPrefix);
                    if (purge)
                        result.Changes.Add(new PlannedChange { Kind = ChangeKind.DeleteFolder, RelativePath = rel, TargetPath = e.Path, RobocopyLabel = e.Label });
                }
                else if (underSrc)
                {
                    var rel = Rel(e.Path, srcPrefix);
                    if (rel.Length == 0) continue;
                    var target = Path.Combine(dst, rel);
                    if (!dstIndex.DirExists(target))
                        result.Changes.Add(new PlannedChange { Kind = ChangeKind.NewFolder, RelativePath = rel, SourcePath = e.Path, TargetPath = target, RobocopyLabel = e.Label });
                }
                continue;
            }

            if (e.IsExtra || (underDst && !underSrc))
            {
                var rel = Rel(e.Path, dstPrefix);
                DateTime? t = dstIndex.TryGet(e.Path, out var x) ? x.TimeUtc : null;
                result.Changes.Add(new PlannedChange
                {
                    Kind = purge ? ChangeKind.Delete : ChangeKind.ExtraKept,
                    RelativePath = rel, TargetPath = e.Path, Size = Math.Max(0, e.Size), TargetTime = t, RobocopyLabel = e.Label,
                });
                continue;
            }

            {
                var rel = underSrc ? Rel(e.Path, srcPrefix) : Path.GetFileName(e.Path);
                var target = Path.Combine(dst, rel);
                DateTime? srcTime = srcIndex.TryGet(e.Path, out var si) ? si.TimeUtc : null;
                ChangeKind kind;
                DateTime? dstTime = null;
                long? dstSize = null;
                if (!dstIndex.FileExists(target, out var tf))
                {
                    kind = ChangeKind.New;
                }
                else
                {
                    dstTime = tf.TimeUtc;
                    dstSize = tf.Size;
                    replaced += tf.Size;
                    // Robocopy treats timestamps within 2 s as equal only with /FFT; be conservative here.
                    // A newer but *smaller* target file is what an interrupted copy leaves behind
                    // (robocopy writes the real time only at the end): finishing it is an update, not a swap.
                    bool unfinished = tf.Size < Math.Max(0, e.Size);
                    kind = srcTime is { } s && dstTime.Value > s.AddSeconds(2) && !unfinished ? ChangeKind.OverwriteNewer : ChangeKind.Update;
                }
                result.Changes.Add(new PlannedChange
                {
                    Kind = kind, Unfinished = dstSize is { } ds && ds < Math.Max(0, e.Size) && srcTime is { } st && dstTime > st, RelativePath = rel, SourcePath = e.Path, TargetPath = target,
                    Size = Math.Max(0, e.Size), SourceTime = srcTime, TargetTime = dstTime, TargetSize = dstSize, RobocopyLabel = e.Label,
                });
            }
        }
        result.BytesReplaced = replaced;
        return result;
    }

    /// <summary>
    /// Lists every folder the classification will look at, several at a time: over a network each listing
    /// waits on the server, so doing them in parallel hides most of that latency.
    /// </summary>
    private static void Prefetch(IReadOnlyList<LogEntry> list, string src, string srcPrefix, string dst, string dstPrefix,
                                 DirIndex srcIndex, DirIndex dstIndex, CancellationToken ct, IProgress<string>? progress)
    {
        var srcDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dstDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in list)
        {
            bool underSrc = e.Path.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase);
            bool underDst = e.Path.StartsWith(dstPrefix, StringComparison.OrdinalIgnoreCase);
            if (e.Kind == LogEntryKind.Directory)
            {
                if (underSrc) dstDirs.Add(Path.GetDirectoryName(Path.Combine(dst, Rel(e.Path, srcPrefix))) ?? dst);
                continue;
            }
            if (e.IsExtra || (underDst && !underSrc)) { if (Path.GetDirectoryName(e.Path) is { } d) dstDirs.Add(d); continue; }
            if (Path.GetDirectoryName(e.Path) is { } sd) srcDirs.Add(sd);
            if (underSrc && Path.GetDirectoryName(Path.Combine(dst, Rel(e.Path, srcPrefix))) is { } td) dstDirs.Add(td);
        }
        int total = srcDirs.Count + dstDirs.Count, done = 0;
        if (total == 0) return;
        using var tick = new Timer(_ => progress?.Report($"Checking the target… {Volatile.Read(ref done):N0} of {total:N0} folders"), null, 0, 300);
        var opts = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
        Parallel.ForEach(dstDirs, opts, d => { dstIndex.Folder(d); Interlocked.Increment(ref done); });
        Parallel.ForEach(srcDirs, opts, d => { srcIndex.Folder(d); Interlocked.Increment(ref done); });
    }

    private static string WithSlash(string p) => p.EndsWith("\\", StringComparison.Ordinal) ? p : p + "\\";

    private static bool PathEq(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static string Rel(string full, string prefixWithSlash) =>
        full.Length <= prefixWithSlash.Length ? "" : full.Substring(prefixWithSlash.Length).TrimEnd('\\');
}
