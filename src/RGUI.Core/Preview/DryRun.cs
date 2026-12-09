using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RGUI.Core.Robocopy;
using RGUI.Core.Run;

namespace RGUI.Core.Preview;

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
    public ChangeKind Kind { get; init; }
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
}

/// <summary>
/// Runs robocopy /L with the user's options and classifies every listed path ourselves by looking at the target.
/// That way the preview never depends on robocopy's translated labels.
/// </summary>
public static class DryRun
{
    public static async Task<PreviewResult> RunAsync(RoboCommand command, string logPath, CancellationToken ct = default)
    {
        var entries = new List<LogEntry>();
        var started = DateTime.UtcNow;
        using var run = RoboRun.Start(new RunRequest { Command = command, ListOnly = true, LogPath = logPath }, e =>
        {
            if (e.Kind is LogEntryKind.File or LogEntryKind.Directory)
                lock (entries) entries.Add(e);
        });
        using (ct.Register(run.Cancel))
        {
            var exit = await run.Completion.ConfigureAwait(false);
            var result = Classify(command, entries);
            result.ExitCode = exit;
            result.Errors.AddRange(run.Errors);
            result.Duration = DateTime.UtcNow - started;
            result.LogPath = logPath;
            return result;
        }
    }

    public static PreviewResult Classify(RoboCommand command, IEnumerable<LogEntry> entries)
    {
        var src = RoboCommand.FullDir(command.Source);
        var dst = RoboCommand.FullDir(command.Target);
        var srcPrefix = WithSlash(src);
        var dstPrefix = WithSlash(dst);
        bool purge = command.Options.DeletesInTarget;
        var result = new PreviewResult { Command = command };
        long replaced = 0;

        foreach (var e in entries)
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
                    if (!Directory.Exists(target))
                        result.Changes.Add(new PlannedChange { Kind = ChangeKind.NewFolder, RelativePath = rel, SourcePath = e.Path, TargetPath = target, RobocopyLabel = e.Label });
                }
                continue;
            }

            if (e.IsExtra || (underDst && !underSrc))
            {
                var rel = Rel(e.Path, dstPrefix);
                DateTime? t = TryTime(e.Path);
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
                var tf = new FileInfo(target);
                DateTime? srcTime = TryTime(e.Path);
                ChangeKind kind;
                DateTime? dstTime = null;
                long? dstSize = null;
                if (!tf.Exists)
                {
                    kind = ChangeKind.New;
                }
                else
                {
                    dstTime = tf.LastWriteTimeUtc;
                    dstSize = tf.Length;
                    replaced += tf.Length;
                    // Robocopy treats timestamps within 2 s as equal only with /FFT; be conservative here.
                    kind = srcTime is { } s && dstTime.Value > s.AddSeconds(2) ? ChangeKind.OverwriteNewer : ChangeKind.Update;
                }
                result.Changes.Add(new PlannedChange
                {
                    Kind = kind, RelativePath = rel, SourcePath = e.Path, TargetPath = target,
                    Size = Math.Max(0, e.Size), SourceTime = srcTime, TargetTime = dstTime, TargetSize = dstSize, RobocopyLabel = e.Label,
                });
            }
        }
        result.BytesReplaced = replaced;
        return result;
    }

    private static DateTime? TryTime(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.LastWriteTimeUtc : null;
        }
        catch (Exception) { return null; }
    }

    private static string WithSlash(string p) => p.EndsWith("\\", StringComparison.Ordinal) ? p : p + "\\";

    private static bool PathEq(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static string Rel(string full, string prefixWithSlash) =>
        full.Length <= prefixWithSlash.Length ? "" : full.Substring(prefixWithSlash.Length).TrimEnd('\\');
}
