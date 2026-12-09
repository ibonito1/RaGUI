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
using RGUI.Core;
using RGUI.Core.Jobs;
using RGUI.Core.Native;
using RGUI.Core.Robocopy;
using RGUI.Core.Run;
using RGUI.Core.Tuning;
using RGUI.Services;

namespace RGUI.ViewModels;

public enum RunPhase { Tuning, Copying, Done }

public partial class RunViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly BatchPreview _batch;
    private readonly bool _benchmark;
    private readonly IReadOnlyList<Job> _jobs;
    private readonly DispatcherTimer _timer;
    private readonly List<double> _speeds = new();
    private readonly CancellationTokenSource _benchCts = new();
    private BatchRun? _run;
    private int _ticks;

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
    }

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
    [ObservableProperty] private string etaText = "";
    [ObservableProperty] private string elapsedText = "";
    [ObservableProperty] private string currentFile = "";
    [ObservableProperty] private string jobText = "";
    [ObservableProperty] private double[] speedHistory = Array.Empty<double>();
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
    public bool IsDone => Phase == RunPhase.Done;
    public string PauseLabel => IsPaused ? "Resume" : "Pause";

    partial void OnPhaseChanged(RunPhase value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsTuning));
        OnPropertyChanged(nameof(IsCopying));
        OnPropertyChanged(nameof(IsDone));
        _main.NotifyRunningChanged();
    }

    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseLabel));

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
            }
            catch (OperationCanceledException) { BenchmarkLines.Add("Benchmark skipped."); }
            catch (Exception e) { BenchmarkLines.Add("Benchmark failed: " + e.Message); }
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
            Tick();
            Finish();
        }
    }

    private void Tick()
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
        if (++_ticks % 4 == 0 && s.Current.State == RunState.Running)
        {
            _speeds.Add(s.Current.BytesPerSecond / 1048576.0);
            if (_speeds.Count > 240) _speeds.RemoveAt(0);
            SpeedHistory = _speeds.ToArray();
        }
        if (Errors.Count != s.Errors)
        {
            Errors.Clear();
            foreach (var e in _run.AllErrors()) Errors.Add(e);
        }
        _main.TaskbarState = IsPaused ? TaskbarItemProgressState.Paused : s.Errors > 0 ? TaskbarItemProgressState.Error : TaskbarItemProgressState.Normal;
        _main.TaskbarValue = frac;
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
