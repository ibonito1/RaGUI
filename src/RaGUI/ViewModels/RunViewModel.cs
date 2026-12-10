using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Shell;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaGUI.Core;
using RaGUI.Core.Hardware;
using RaGUI.Core.Jobs;
using RaGUI.Core.Native;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Run;
using RaGUI.Core.Tuning;
using RaGUI.Infrastructure;
using RaGUI.Services;
using Wpf.Ui.Controls;

namespace RaGUI.ViewModels;

public enum RunPhase { Tuning, Copying, Done }

/// <summary>One item of the batch in the foldout list.</summary>
public partial class JobRow : ObservableObject
{
    public JobRow(string name) => Name = name;
    public string Name { get; }
    [ObservableProperty] private double fraction;
    [ObservableProperty] private string copiedText = "";
    [ObservableProperty] private string stateText = "Waiting";
    [ObservableProperty] private bool isActive;
}

public sealed class RecentRow
{
    public string Name { get; init; } = "";
    public string SizeText { get; init; } = "";
}

public partial class RunViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly BatchPreview _batch;
    private readonly bool _benchmark;
    private readonly IReadOnlyList<Job> _jobs;
    private readonly DispatcherTimer _timer;
    private readonly List<System.Windows.Point> _speeds = new();
    private readonly CancellationTokenSource _benchCts = new();
    private BatchRun? _run;

    public RunViewModel(MainViewModel main, BatchPreview batch, bool benchmark, IReadOnlyList<Job> jobs)
    {
        _main = main;
        _batch = batch;
        _benchmark = benchmark;
        _jobs = jobs;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => Tick();
        title = batch.Operation switch { Operation.Move => "Moving", Operation.Mirror => "Mirroring", _ => "Copying" };
        RouteText = jobs.Count == 1 ? $"{jobs[0].Command.Source}  →  {jobs[0].Command.Target}" : $"{jobs.Count} jobs  →  {jobs[0].Command.Target}";
        settingText = batch.ApplyTuning ? batch.Plan.Setting.Describe() : "your own settings";

        SourceTitle = batch.Source?.Class.DisplayName() ?? "Source";
        TargetTitle = batch.Target?.Class.DisplayName() ?? "Target";
        SourceIcon = batch.Source is { } s ? DeviceClassToSymbolConverter.Symbol(s.Class) : SymbolRegular.Folder24;
        TargetIcon = batch.Target is { } t ? DeviceClassToSymbolConverter.Symbol(t.Class) : SymbolRegular.FolderOpen24;
        SourceFullPath = jobs.Count == 1 ? jobs[0].Command.Source : CommonDir(jobs.Select(j => j.Command.Source));
        TargetFullPath = jobs.Count == 1 ? jobs[0].Command.Target : CommonDir(jobs.Select(j => j.Command.Target));
        SourcePath = CompactPath(SourceFullPath);
        TargetPath = CompactPath(TargetFullPath);
        foreach (var i in batch.Items)
        {
            var label = i.Job.Label;
            var arrow = label.IndexOf(" → ", StringComparison.Ordinal);
            Items.Add(new JobRow(arrow > 0 ? label.Substring(0, arrow) : label));
        }
        isItemsOpen = batch.Items.Count > 1;
        itemsSummary = batch.Items.Count == 1 ? "1 item" : $"{batch.Items.Count} items";
    }

    /// <summary>"C:\Users\me\…\Footage\Day 14" — keeps the root and the last two folders.</summary>
    private static string CompactPath(string path)
    {
        if (path.Length <= 36) return path;
        var parts = path.TrimEnd('\\').Split('\\');
        if (parts.Length <= 3) return path;
        return parts[0] + "\\…\\" + parts[parts.Length - 2] + "\\" + parts[parts.Length - 1];
    }

    private static string CommonDir(IEnumerable<string> paths)
    {
        string? common = null;
        foreach (var p in paths)
        {
            var dir = p.TrimEnd('\\');
            if (common is null) { common = dir; continue; }
            while (common.Length > 0 && !(dir.Equals(common, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(common + "\\", StringComparison.OrdinalIgnoreCase)))
                common = Path.GetDirectoryName(common) ?? "";
        }
        return string.IsNullOrEmpty(common) ? "several places" : common!;
    }

    public string SourceTitle { get; }
    public string TargetTitle { get; }
    public string SourcePath { get; }
    public string TargetPath { get; }
    public string SourceFullPath { get; }
    public string TargetFullPath { get; }
    public SymbolRegular SourceIcon { get; }
    public SymbolRegular TargetIcon { get; }
    public ObservableCollection<JobRow> Items { get; } = new();
    public ObservableCollection<RecentRow> RecentFiles { get; } = new();
    /// <summary>The two newest files, shown while the list is folded.</summary>
    public ObservableCollection<RecentRow> RecentTop { get; } = new();
    [ObservableProperty] private bool isRecentOpen;
    public bool HasMoreRecent => RecentFiles.Count > 2;
    [ObservableProperty] private bool isItemsOpen;
    [ObservableProperty] private string itemsSummary;
    [ObservableProperty] private bool showProblems;
    [ObservableProperty] private string peakText = "";
    private int _recentVersion = -1;
    private DateTime _recentAt;
    private double _peak;

    [ObservableProperty] private string title;
    public string RouteText { get; }

    [ObservableProperty] private RunPhase phase = RunPhase.Tuning;
    [ObservableProperty] private string phaseText = "Getting ready…";
    [ObservableProperty] private string settingText;
    [ObservableProperty] private double progress;      // 0..100
    [ObservableProperty] private bool isIndeterminate = true;
    [ObservableProperty] private string percentText = "";
    [ObservableProperty] private string bytesText = "";
    [ObservableProperty] private string filesText = "";
    [ObservableProperty] private string speedText = "";
    /// <summary>" · avg 55,8 MB/s": bytes copied so far over copying time (pauses excluded).</summary>
    [ObservableProperty] private string averageText = "";
    [ObservableProperty] private double averageMBps;
    [ObservableProperty] private string etaText = "";
    [ObservableProperty] private string elapsedText = "";
    [ObservableProperty] private string currentFile = "";
    [ObservableProperty] private string jobText = "";
    /// <summary>(seconds of copying, MB/s) on every refresh; the graph shows the last 90 s.</summary>
    [ObservableProperty] private System.Windows.Point[] speedHistory = Array.Empty<System.Windows.Point>();
    [ObservableProperty] private bool isPaused;
    [ObservableProperty] private int errorCount;

    // Result
    [ObservableProperty] private string resultHeadline = "";
    [ObservableProperty] private string resultStats = "";
    [ObservableProperty] private bool resultOk;
    [ObservableProperty] private bool resultFailed;

    public ObservableCollection<string> BenchmarkLines { get; } = new();
    public ObservableCollection<ErrorInfo> Errors { get; } = new();
    public ObservableCollection<string> ResultLines { get; } = new();

    public bool IsRunning => Phase != RunPhase.Done;
    public bool IsTuning => Phase == RunPhase.Tuning;
    public bool IsCopying => Phase == RunPhase.Copying;
    /// <summary>Copying and not paused: the progress bar shows its moving highlight.</summary>
    public bool IsMoving => IsCopying && !IsPaused;
    public bool IsDone => Phase == RunPhase.Done;
    public string PauseLabel => IsPaused ? "Resume" : "Pause";
    public string StateLabel => IsPaused && IsCopying ? "Paused" : Title;

    partial void OnPhaseChanged(RunPhase value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsTuning));
        OnPropertyChanged(nameof(IsCopying));
        OnPropertyChanged(nameof(IsMoving));
        OnPropertyChanged(nameof(IsDone));
        _main.NotifyRunningChanged();
    }

    partial void OnIsPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMoving));
        OnPropertyChanged(nameof(PauseLabel));
        OnPropertyChanged(nameof(StateLabel));
    }

    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(StateLabel));

    public async Task StartAsync()
    {
        using var awake = new KeepAwake();
        _main.TaskbarState = TaskbarItemProgressState.Indeterminate;

        if (_benchmark && _batch.Source is not null && _batch.Target is not null)
        {
            Phase = RunPhase.Tuning;
            PhaseText = "Finding the fastest settings for these drives…";
            var lines = new Progress<string>(s => PhaseText = s);
            try
            {
                var preview = _batch.Items.First(i => !i.Job.CanRename && i.Preview is not null).Preview!;
                // Benchmark on all copies of the batch, not just the first job.
                var merged = new Core.Preview.PreviewResult { Command = preview.Command };
                foreach (var i in _batch.Items.Where(i => !i.Job.CanRename && i.Preview is not null)) merged.Changes.AddRange(i.Preview!.Copies);
                var (plan, result) = await AppServices.Tuner.BenchmarkAsync(_batch.Plan, _batch.Source, _batch.Target, _batch.Size, merged, lines, _benchCts.Token);
                foreach (var t in result.Trials.OrderByDescending(t => t.Round).ThenByDescending(t => t.MBps).Take(8))
                    BenchmarkLines.Add($"{t.Setting.Describe()}: {t.MBps:0} MB/s");
                if (result.Winner is not null) _batch.Plan = plan;
                else if (result.SkipReason is not null) BenchmarkLines.Add(result.SkipReason);
                if (result.LeftoverFolder is not null) BenchmarkLines.Add(LeftoverNote(result.LeftoverFolder));
            }
            catch (OperationCanceledException) { BenchmarkLines.Add("Benchmark skipped."); }
            catch (Core.Tuning.BenchmarkException e) when (e.IsAccessProblem)
            {
                // The target refused a write. Robocopy would run into the same wall (and repeat it file by file),
                // so stop here and say what happened.
                var stopLines = new List<string>
                {
                    e.Message,
                    "Nothing was copied. RaGUI stopped before starting robocopy, which would have hit the same problem.",
                    "Check that you can still create files in the target folder (for example in Explorer), then try again.",
                };
                if (e.LeftoverFolder is not null) stopLines.Add(LeftoverNote(e.LeftoverFolder));
                FinishWithoutCopy("Stopped: the target refused to write", stopLines);
                return;
            }
            catch (Exception e)
            {
                BenchmarkLines.Add("Benchmark failed: " + e.Message);
                if (e is Core.Tuning.BenchmarkException { LeftoverFolder: { } left }) BenchmarkLines.Add(LeftoverNote(left));
            }
            SettingText = _batch.ApplyTuning ? _batch.Plan.Setting.Describe() : "your own settings";
        }

        Phase = RunPhase.Copying;
        PhaseText = _batch.AllInstantRenames ? "Moving…" : $"{Title} with {SettingText}";
        IsIndeterminate = _batch.BytesToCopy == 0;
        _run = new BatchRun(_batch, AppServices.Config);
        _timer.Start();
        try
        {
            await Task.Run(() => _run.RunAsync());
        }
        finally
        {
            _timer.Stop();
            Tick(true);
            Finish();
        }
    }

    private void Tick() => Tick(false);

    private void Tick(bool final)
    {
        if (_run is null) return;
        var s = _run.Snapshot();
        double frac = s.Fraction;
        Progress = frac * 100;
        PercentText = IsIndeterminate ? "" : $"{frac * 100:0}%";
        BytesText = $"{Format.Bytes(s.BytesDone)} of {Format.Bytes(s.BytesExpected)}";
        FilesText = $"{Format.Count(s.FilesDone)} of {Format.Count(s.FilesExpected)} files";
        SpeedText = s.Current.BytesPerSecond > 0 ? Format.Speed(s.Current.BytesPerSecond) : IsPaused ? "paused" : "";
        EtaText = s.Eta is { } eta ? $"{Format.Duration(eta)} left" : "";
        ElapsedText = Format.Duration(s.Elapsed);
        CurrentFile = s.Current.CurrentFile;
        JobText = s.JobCount > 1 ? $"Job {s.JobIndex + 1} of {s.JobCount}: {s.JobLabel}" : "";
        ErrorCount = s.Errors;

        // Sample the speed for the sparkline every ~0.6 s.
        if (s.Current.State == RunState.Running)
        {
            double t = s.Elapsed.TotalSeconds;
            // Skip the zeros before the first measurement; afterwards every refresh adds a point.
            if (_speeds.Count == 0 ? s.Current.BytesPerSecond > 0 : t > _speeds[_speeds.Count - 1].X)
            {
                _speeds.Add(new System.Windows.Point(t, s.Current.BytesPerSecond / 1048576.0));
                while (_speeds.Count > 2 && t - _speeds[0].X > Controls.Sparkline.MaxSpanSeconds + 2) _speeds.RemoveAt(0);
                SpeedHistory = _speeds.ToArray();
            }
        }
        UpdateItems(s);
        // The file list is rebuilt at most ~2x per second: rebuilding it on every 150 ms tick costs UI time.
        if (_run.RecentVersion != _recentVersion && (final || (DateTime.UtcNow - _recentAt).TotalMilliseconds >= 500))
        {
            _recentAt = DateTime.UtcNow;
            _recentVersion = _run.RecentVersion;
            RecentFiles.Clear();
            RecentTop.Clear();
            foreach (var f in _run.RecentFiles().Take(20))
            {
                var row = new RecentRow { Name = ShortName(f.Path), SizeText = f.Size > 0 ? Format.Bytes(f.Size) : "" };
                RecentFiles.Add(row);
                if (RecentTop.Count < 2) RecentTop.Add(row);
            }
            OnPropertyChanged(nameof(HasMoreRecent));
        }
        if (s.Current.BytesPerSecond > _peak)
        {
            _peak = s.Current.BytesPerSecond;
        }
        if (s.Current.State == RunState.Running && s.Elapsed.TotalSeconds >= 2 && s.BytesDone > 0)
        {
            double avg = s.BytesDone / s.Elapsed.TotalSeconds;
            AverageMBps = avg / 1048576.0;
            AverageText = $"  ·  avg {Format.Speed(avg)}";
        }
        if (_peak > 0) PeakText = AverageMBps > 0 ? $"avg {Format.Speed(AverageMBps * 1048576.0)}  ·  peak {Format.Speed(_peak)}" : $"peak {Format.Speed(_peak)}";
        if (Errors.Count != s.Errors)
        {
            Errors.Clear();
            foreach (var e in _run.AllErrors()) Errors.Add(e);
        }
        _main.TaskbarState = IsPaused ? TaskbarItemProgressState.Paused : s.Errors > 0 ? TaskbarItemProgressState.Error : TaskbarItemProgressState.Normal;
        _main.TaskbarValue = frac;
    }

    private void UpdateItems(BatchSnapshot s)
    {
        if (_run is null) return;
        var jobs = _run.Jobs();
        int running = 0, done = 0;
        for (int i = 0; i < jobs.Count && i < Items.Count; i++)
        {
            var j = jobs[i];
            var row = Items[i];
            row.Fraction = j.Fraction;
            row.IsActive = j.State == JobState.Running;
            row.StateText = j.State switch
            {
                JobState.Running => IsPaused ? "Paused" : "Copying",
                JobState.Done => _batch.Items[i].Job.CanRename ? "Moved" : "Done",
                JobState.Failed => "Problems",
                JobState.Skipped => "Not run",
                _ => "Waiting",
            };
            row.CopiedText = j.BytesExpected > 0
                ? (j.State == JobState.Waiting ? Format.Bytes(j.BytesExpected) : $"{Format.Bytes(j.BytesDone)} of {Format.Bytes(j.BytesExpected)}")
                : j.State == JobState.Done ? "" : "nothing to copy";
            if (j.State == JobState.Running) running++;
            if (j.State is JobState.Done or JobState.Failed) done++;
        }
        ItemsSummary = Items.Count == 1 ? "1 item"
            : running > 0 ? $"{done + 1} of {Items.Count} copying" : $"{done} of {Items.Count} done";
    }

    private string ShortName(string path)
    {
        foreach (var j in _jobs)
        {
            var src = j.Command.Source.TrimEnd('\\') + "\\";
            if (path.StartsWith(src, StringComparison.OrdinalIgnoreCase)) return path.Substring(src.Length);
        }
        return Path.GetFileName(path);
    }

    [RelayCommand]
    private void ToggleItems() => IsItemsOpen = !IsItemsOpen;

    [RelayCommand]
    private void ToggleRecent() => IsRecentOpen = !IsRecentOpen;

    private static string LeftoverNote(string folder) =>
        $"Couldn't remove the speed test folder {folder}. It holds copies of some of your files: please delete it.";

    /// <summary>Ends the screen before robocopy ever started (e.g. the benchmark found the target read-only).</summary>
    private void FinishWithoutCopy(string headline, IEnumerable<string> lines)
    {
        Phase = RunPhase.Done;
        IsIndeterminate = false;
        PhaseText = "";
        Title = "Stopped";
        ResultOk = false;
        ResultFailed = true;
        ResultHeadline = headline;
        ResultLines.Clear();
        foreach (var l in lines) ResultLines.Add(l);
        ResultStats = "";
        _main.TaskbarState = TaskbarItemProgressState.Error;
        System.Windows.Application.Current?.MainWindow?.Dispatcher.BeginInvoke(new Action(() => Infrastructure.WindowFlash.Flash()));
    }

    private void Finish()
    {
        Phase = RunPhase.Done;
        IsIndeterminate = false;
        PhaseText = "";
        Title = _run?.Cancelled == true ? "Stopped" : "Done";
        var outcomes = _run?.Outcomes ?? new List<JobOutcome>();
        var worst = outcomes.Count == 0 ? new ExitCode(0, _run?.Cancelled ?? false)
            : outcomes.OrderByDescending(o => o.Exit.Cancelled ? 100 : o.Exit.Raw).First().Exit;
        if (_run?.Cancelled == true) worst = new ExitCode(worst.Raw, cancelled: true);

        ResultOk = worst.IsSuccess;
        ResultFailed = !worst.IsSuccess;
        ResultHeadline = _batch.AllInstantRenames && worst.IsSuccess ? "Moved" : worst.Headline;
        ResultLines.Clear();
        foreach (var l in worst.Explain()) ResultLines.Add(l);
        foreach (var o in outcomes.Where(o => o.RenameError is not null)) ResultLines.Add($"Couldn't move {o.Job.Command.Source}: {o.RenameError}");
        // Robocopy's own words for what went wrong: the generic explanation of the exit code isn't enough.
        if (!worst.IsSuccess && !worst.Cancelled)
            foreach (var line in outcomes.Where(o => !o.Exit.IsSuccess).SelectMany(o => o.RobocopyErrorLines()).Distinct().Take(4))
                ResultLines.Add("Robocopy: " + line);

        var s = _run?.Snapshot();
        var bytes = outcomes.Sum(o => o.Bytes);
        var secs = outcomes.Sum(o => o.Elapsed.TotalSeconds);
        var mbps = secs > 0.5 ? bytes / 1048576.0 / secs : 0;
        ResultStats = s is null ? "" :
            $"{Format.Bytes(bytes)} in {Format.Duration(TimeSpan.FromSeconds(secs))}" + (mbps > 0 ? $" · average {mbps:0} MB/s" : "") +
            (s.Errors > 0 ? $" · {s.Errors} errors" : "");

        _main.TaskbarState = worst.IsSuccess ? TaskbarItemProgressState.None : TaskbarItemProgressState.Error;
        System.Windows.Application.Current?.MainWindow?.Dispatcher.BeginInvoke(new Action(() => Infrastructure.WindowFlash.Flash()));

        // Learn: remember real throughput for these drives (only meaningful for sizeable copies).
        if (worst.IsSuccess && _batch.ApplyTuning && bytes > 256L << 20 && mbps > 0 && _batch.Source is not null && _batch.Target is not null)
            AppServices.Tuner.RecordRun(_batch.Source, _batch.Target, _batch.Size, _batch.Plan.Setting, mbps);
    }

    [RelayCommand]
    private void PauseResume()
    {
        if (_run is null) return;
        if (IsPaused) { _run.Resume(); IsPaused = false; }
        else { _run.Pause(); IsPaused = true; }
    }

    [RelayCommand]
    private void Cancel()
    {
        _benchCts.Cancel();
        _run?.Cancel();
    }

    [RelayCommand]
    private void SkipBenchmark() => _benchCts.Cancel();

    [RelayCommand]
    private void OpenLog()
    {
        var log = _run?.Outcomes.LastOrDefault(o => o.LogPath.Length > 0)?.LogPath;
        if (log is not null && File.Exists(log)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{log}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void OpenTarget()
    {
        var t = _jobs.FirstOrDefault()?.Command.Target;
        if (t is not null && Directory.Exists(t)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{t}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void Done() => _main.GoHome();

    [RelayCommand]
    private void RunAgain() => _main.ShowPreview(_jobs, _batch.Operation, _batch.ApplyTuning);
}
