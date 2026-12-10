using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RaGUI.Core.Config;
using RaGUI.Core.Hardware;
using RaGUI.Core.Preview;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Run;
using RaGUI.Core.Tuning;

namespace RaGUI.Core.Jobs;

public sealed class BatchItem
{
    public Job Job { get; init; } = new();
    public PreviewResult? Preview { get; set; }
}

/// <summary>Everything the preview screen shows, for one or more jobs that share a target.</summary>
public sealed class BatchPreview
{
    public Operation Operation { get; init; }
    public List<BatchItem> Items { get; } = new();
    public DriveProfile? Source { get; set; }
    public DriveProfile? Target { get; set; }
    public SizeProfile Size { get; set; } = new();
    public TunePlan Plan { get; set; } = new();
    public SafetyReport Safety { get; set; } = new();
    /// <summary>Apply <see cref="Plan"/> to the commands when running. Off when the user hand-picked performance options.</summary>
    public bool ApplyTuning { get; set; } = true;

    public IEnumerable<PlannedChange> AllChanges => Items.Where(i => i.Preview is not null).SelectMany(i => i.Preview!.Changes);
    public long BytesToCopy => Items.Where(i => !i.Job.CanRename).Sum(i => i.Preview?.BytesToCopy ?? 0);
    public long FilesToCopy => Items.Where(i => !i.Job.CanRename).Sum(i => i.Preview?.FilesToCopy ?? 0);
    public bool AllInstantRenames => Items.Count > 0 && Items.All(i => i.Job.CanRename);
}

public static class BatchPlanner
{
    /// <summary>Probe drives, dry-run every job, profile the data, pick settings, run safety checks.</summary>
    public static async Task<BatchPreview> PrepareAsync(IReadOnlyList<Job> jobs, Operation op, AppConfig config, AutoTuner tuner,
        IProgress<string>? progress = null, CancellationToken ct = default, Action<DriveProfile, DriveProfile>? drivesReady = null)
    {
        var batch = new BatchPreview { Operation = op };
        foreach (var j in jobs) batch.Items.Add(new BatchItem { Job = j });
        if (jobs.Count == 0) return batch;

        // Blockers first: no point dry-running a job that would copy a folder into itself.
        var pathReport = new SafetyReport();
        foreach (var j in jobs) pathReport.Issues.AddRange(SafetyCheck.CheckPaths(j.Command).Issues);
        if (pathReport.Blocked)
        {
            batch.Safety = pathReport;
            return batch;
        }

        progress?.Report("Looking at the drives…");
        var (src, dst) = await DriveProbe.ProbePairAsync(jobs[0].Command.Source, jobs[0].Command.Target).ConfigureAwait(false);
        // If items come from several source drives, the slowest one decides.
        foreach (var other in jobs.Skip(1).Select(j => j.Command.Source).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var p = await Task.Run(() => DriveProbe.Probe(other), ct).ConfigureAwait(false);
            if (p.Class.TypicalMBps() < src.Class.TypicalMBps()) src = p;
        }
        batch.Source = src;
        batch.Target = dst;
        drivesReady?.Invoke(src, dst);

        for (int i = 0; i < batch.Items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = batch.Items[i];
            progress?.Report(batch.Items.Count == 1 ? "Comparing source and target…" : $"Comparing {i + 1} of {batch.Items.Count}…");
            item.Preview = await DryRun.RunAsync(item.Job.Command, config.NewLogPath("preview"), ct,
                progress is null ? null : new Prefixed(progress, batch.Items.Count == 1 ? "" : $"{i + 1} of {batch.Items.Count}: ")).ConfigureAwait(false);
            item.Preview.MarkUnfinished(config.WrittenByInterruptedRun);
        }

        batch.Size = SizeProfile.From(batch.Items.Where(i => !i.Job.CanRename && i.Preview is not null)
            .SelectMany(i => i.Preview!.Copies).Select(c => c.Size));
        batch.Plan = tuner.QuickPlan(src, dst, batch.Size);

        var safety = new SafetyReport();
        foreach (var item in batch.Items)
        {
            var rep = SafetyCheck.Check(item.Job.Command, item.Preview!, src, dst, config.Settings.DeleteConfirmThreshold);
            foreach (var issue in rep.Issues)
                if (!safety.Issues.Any(x => x.Title == issue.Title)) safety.Issues.Add(issue);
            safety.TypedConfirmation ??= rep.TypedConfirmation;
        }
        // Deletions add up across jobs.
        long totalDel = batch.Items.Sum(i => (i.Preview?.FilesToDelete ?? 0) + (i.Preview?.FoldersToDelete ?? 0));
        if (totalDel >= config.Settings.DeleteConfirmThreshold && batch.Items.Count > 1) safety.TypedConfirmation = "DELETE";
        batch.Safety = safety;
        return batch;
    }
}

/// <summary>Aggregated progress over the jobs of a batch.</summary>
public sealed class BatchSnapshot
{
    public int JobIndex { get; init; }
    public int JobCount { get; init; }
    public string JobLabel { get; init; } = "";
    public RunSnapshot Current { get; init; } = new();
    public long BytesDone { get; init; }
    public long BytesExpected { get; init; }
    public long FilesDone { get; init; }
    public long FilesExpected { get; init; }
    public int Errors { get; init; }
    public TimeSpan Elapsed { get; init; }
    public double Fraction => BytesExpected > 0 ? Math.Min(1, (double)BytesDone / BytesExpected) : FilesExpected > 0 ? Math.Min(1, (double)FilesDone / FilesExpected) : 0;
    public TimeSpan? Eta { get; init; }
}

public sealed class JobOutcome
{
    public Job Job { get; init; } = new();
    public ExitCode Exit { get; init; }
    public bool Renamed { get; init; }
    public string? RenameError { get; init; }
    public IReadOnlyList<ErrorInfo> Errors { get; init; } = Array.Empty<ErrorInfo>();
    /// <summary>What robocopy printed to its console; only errors before the log opened end up here.</summary>
    public IReadOnlyList<string> ConsoleLines { get; init; } = Array.Empty<string>();
    public string LogPath { get; init; } = "";

    private static readonly System.Text.RegularExpressions.Regex ConsoleError = new(
        @"\b(ERROR|FEHLER|ERREUR|ERRORE|ERRO)\b|\(0x[0-9A-Fa-f]{8}\)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Robocopy's own description of what failed: logged errors first, else error lines from its console.</summary>
    public IEnumerable<string> RobocopyErrorLines()
    {
        if (Errors.Count > 0)
        {
            foreach (var e in Errors)
                yield return e.Message.Length > 0 ? $"{e.RobocopyText} ({e.Message})" : e.RobocopyText;
            yield break;
        }
        foreach (var l in ConsoleLines.Where(l => ConsoleError.IsMatch(l))) yield return l.Trim();
    }
    public long Bytes { get; init; }
    public TimeSpan Elapsed { get; init; }
}

/// <summary>A file robocopy reported as copied, newest first.</summary>
public sealed class RecentFile
{
    public string Path { get; init; } = "";
    public long Size { get; init; }
}

public enum JobState { Waiting, Running, Done, Failed, Skipped }

/// <summary>Progress of one job of a batch.</summary>
public sealed class JobProgress
{
    public int Index { get; init; }
    public long BytesDone { get; init; }
    public long BytesExpected { get; init; }
    public JobState State { get; init; }
    public double Fraction => State == JobState.Done ? 1 : BytesExpected > 0 ? Math.Min(1, (double)BytesDone / BytesExpected) : 0;
}

/// <summary>Runs a prepared batch job by job.</summary>
public sealed class BatchRun
{
    private readonly BatchPreview _batch;
    private readonly AppConfig _config;
    private readonly object _lock = new();
    private readonly Stopwatch _clock = new();
    private RoboRun? _current;
    private int _index;
    private long _bytesBefore, _filesBefore;
    private int _errorsBefore;
    private volatile bool _cancelled;
    private bool _paused;
    private bool _finished;
    private readonly LinkedList<RecentFile> _recent = new();
    private int _recentVersion;
    private const int RecentMax = 50;

    public BatchRun(BatchPreview batch, AppConfig config)
    {
        _batch = batch;
        _config = config;
    }

    public List<JobOutcome> Outcomes { get; } = new();
    public bool Cancelled => _cancelled;
    public RoboRun? CurrentRun { get { lock (_lock) return _current; } }

    /// <summary>The exact commands that will run (tuning applied).</summary>
    public RoboCommand EffectiveCommand(Job job)
    {
        var cmd = job.Command.Clone();
        if (_batch.ApplyTuning) _batch.Plan.Setting.ApplyTo(cmd.Options);
        return cmd;
    }

    public async Task RunAsync()
    {
        _clock.Start();
        for (int i = 0; i < _batch.Items.Count && !_cancelled; i++)
        {
            var item = _batch.Items[i];
            lock (_lock) _index = i;

            if (item.Job.CanRename)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    JobPlanner.Rename(item.Job);
                    lock (_lock) Outcomes.Add(new JobOutcome { Job = item.Job, Exit = new ExitCode(1), Renamed = true, Elapsed = sw.Elapsed });
                }
                catch (Exception e)
                {
                    lock (_lock) Outcomes.Add(new JobOutcome { Job = item.Job, Exit = new ExitCode(16), RenameError = e.Message, Elapsed = sw.Elapsed });
                }
                continue;
            }

            var req = new RunRequest
            {
                Command = EffectiveCommand(item.Job),
                LogPath = _config.NewLogPath("copy"),
                ExpectedBytes = item.Preview?.BytesToCopy ?? 0,
                ExpectedFiles = item.Preview?.FilesToCopy ?? 0,
            };
            // Remember the run until it finishes: if it's cancelled or RaGUI dies, the next preview knows which
            // target files were being written and treats them as unfinished.
            var mark = new InterruptedRun { Target = RoboCommand.FullDir(req.Command.Target), StartedUtc = DateTime.UtcNow };
            lock (_config.Interrupted) _config.Interrupted.Add(mark);
            _config.TrySave();
            var run = RoboRun.Start(req, OnEntry);
            lock (_lock)
            {
                _current = run;
                if (_paused) run.Pause();
            }
            var exit = await run.Completion.ConfigureAwait(false);
            lock (_config.Interrupted)
            {
                if (exit.Cancelled || !exit.IsSuccess) mark.EndedUtc = DateTime.UtcNow;
                else _config.Interrupted.Remove(mark);
                // A later full run to the same folder supersedes older marks only if it succeeded.
                if (exit.IsSuccess) _config.Interrupted.RemoveAll(r => string.Equals(r.Target, mark.Target, StringComparison.OrdinalIgnoreCase));
                if (_config.Interrupted.Count > 20) _config.Interrupted.RemoveRange(0, _config.Interrupted.Count - 20);
            }
            _config.TrySave();
            var snap = run.Snapshot();
            lock (_lock)
            {
                _bytesBefore += snap.BytesDone;
                _filesBefore += snap.FilesDone;
                _errorsBefore += snap.ErrorCount;
                _current = null;
                Outcomes.Add(new JobOutcome
                {
                    Job = item.Job, Exit = exit, Errors = run.Errors, ConsoleLines = run.ConsoleLines, LogPath = req.LogPath, Bytes = snap.BytesDone, Elapsed = snap.Elapsed,
                });
            }
            run.Dispose();
        }
        _clock.Stop();
        lock (_lock) _finished = true;
    }

    private void OnEntry(LogEntry e)
    {
        if (e.Kind != LogEntryKind.File || e.IsExtra || e.Path.Length == 0) return;
        lock (_lock)
        {
            _recent.AddFirst(new RecentFile { Path = e.Path, Size = e.Size });
            if (_recent.Count > RecentMax) _recent.RemoveLast();
            _recentVersion++;
        }
    }

    /// <summary>Changes whenever a new file shows up in <see cref="RecentFiles"/>.</summary>
    public int RecentVersion { get { lock (_lock) return _recentVersion; } }

    /// <summary>The most recently copied files, newest first.</summary>
    public IReadOnlyList<RecentFile> RecentFiles() { lock (_lock) return _recent.ToList(); }

    /// <summary>Progress of every job, in batch order.</summary>
    public IReadOnlyList<JobProgress> Jobs()
    {
        lock (_lock)
        {
            var list = new List<JobProgress>(_batch.Items.Count);
            for (int i = 0; i < _batch.Items.Count; i++)
            {
                var item = _batch.Items[i];
                long expected = item.Job.CanRename ? 0 : item.Preview?.BytesToCopy ?? 0;
                if (i < Outcomes.Count)
                {
                    var o = Outcomes[i];
                    var state = o.Exit.Cancelled ? JobState.Skipped : o.Exit.IsSuccess ? JobState.Done : JobState.Failed;
                    list.Add(new JobProgress { Index = i, BytesDone = o.Renamed ? expected : o.Bytes, BytesExpected = expected, State = state });
                }
                else if (i == _index && !_finished && !_cancelled)
                {
                    list.Add(new JobProgress { Index = i, BytesDone = _current?.Snapshot().BytesDone ?? 0, BytesExpected = expected, State = JobState.Running });
                }
                else
                {
                    list.Add(new JobProgress { Index = i, BytesExpected = expected, State = _finished || _cancelled ? JobState.Skipped : JobState.Waiting });
                }
            }
            return list;
        }
    }

    public BatchSnapshot Snapshot()
    {
        lock (_lock)
        {
            var cur = _current?.Snapshot() ?? new RunSnapshot { State = _clock.IsRunning ? RunState.Starting : RunState.Finished };
            long bytes = _bytesBefore + cur.BytesDone;
            long expected = _batch.BytesToCopy;
            var label = _index < _batch.Items.Count ? _batch.Items[_index].Job.Label : "";
            double etaSpeed = cur.AverageBytesPerSecond > 1 ? cur.AverageBytesPerSecond : cur.BytesPerSecond;
            TimeSpan? eta = etaSpeed > 1 && expected > bytes && !_paused ? TimeSpan.FromSeconds((expected - bytes) / etaSpeed) : null;
            return new BatchSnapshot
            {
                JobIndex = _index,
                JobCount = _batch.Items.Count,
                JobLabel = label,
                Current = cur,
                BytesDone = bytes,
                BytesExpected = expected,
                FilesDone = _filesBefore + cur.FilesDone,
                FilesExpected = _batch.FilesToCopy,
                Errors = _errorsBefore + cur.ErrorCount,
                Elapsed = _clock.Elapsed,
                Eta = eta,
            };
        }
    }

    public IReadOnlyList<ErrorInfo> AllErrors()
    {
        lock (_lock)
        {
            var l = Outcomes.SelectMany(o => o.Errors).ToList();
            if (_current is not null) l.AddRange(_current.Errors);
            return l;
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            _paused = true;
            _current?.Pause();
            _clock.Stop();
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            _paused = false;
            _current?.Resume();
            _clock.Start();
        }
    }

    public bool IsPaused { get { lock (_lock) return _paused; } }

    public void Cancel()
    {
        _cancelled = true;
        lock (_lock) _current?.Cancel();
    }
}

/// <summary>Puts "2 of 3: " in front of progress messages from one job of a batch.</summary>
internal sealed class Prefixed : IProgress<string>
{
    private readonly IProgress<string> _inner;
    private readonly string _prefix;
    public Prefixed(IProgress<string> inner, string prefix) { _inner = inner; _prefix = prefix; }
    public void Report(string value) => _inner.Report(_prefix + value);
}
