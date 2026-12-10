using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaGUI.Core;
using RaGUI.Core.Hardware;
using RaGUI.Core.Jobs;
using RaGUI.Core.Preview;
using RaGUI.Core.Robocopy;
using RaGUI.Core.Tuning;
using RaGUI.Services;

namespace RaGUI.ViewModels;

public sealed class KindChip
{
    public KindChip(ChangeKind? kind, string label, long count, long bytes)
    {
        Kind = kind;
        Label = label;
        Count = count;
        Bytes = bytes;
    }

    public ChangeKind? Kind { get; }
    public string Label { get; }
    public long Count { get; }
    public long Bytes { get; }
    public string CountText => Format.Count(Count);
    public string BytesText => Bytes > 0 ? Format.Bytes(Bytes) : "";
    public bool IsEmpty => Count == 0;
}

public partial class PreviewViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly IReadOnlyList<Job> _jobs;
    private readonly Operation _op;
    private readonly bool _applyTuning;
    private readonly CancellationTokenSource _cts = new();
    private ICollectionView? _view;

    public PreviewViewModel(MainViewModel main, IReadOnlyList<Job> jobs, Operation op, bool applyTuning)
    {
        _main = main;
        _jobs = jobs;
        _op = op;
        _applyTuning = applyTuning;
        Title = op switch { Operation.Move => "Move preview", Operation.Mirror => "Mirror preview", _ => "Copy preview" };
        RouteText = jobs.Count == 1 ? $"{jobs[0].Command.Source}  →  {jobs[0].Command.Target}" : $"{jobs.Count} jobs  →  {jobs[0].Command.Target}";
    }

    public string Title { get; }
    public string RouteText { get; }

    [ObservableProperty] private bool isLoading = true;
    [ObservableProperty] private string status = "Starting…";
    [ObservableProperty] private BatchPreview? batch;
    [ObservableProperty] private ChangeKind? filterKind;
    [ObservableProperty] private string search = "";
    [ObservableProperty] private bool runBenchmark;
    [ObservableProperty] private string confirmText = "";
    [ObservableProperty] private string? loadError;
    /// <summary>Drives are known a second in, long before the comparison ends: the page shows them right away.</summary>
    [ObservableProperty] private DriveProfile? earlySource;
    [ObservableProperty] private DriveProfile? earlyTarget;
    /// <summary>The user pressed Start while the comparison was still running.</summary>
    [ObservableProperty] private bool startWhenReady;
    [ObservableProperty] private string? autoStartNote;
    private bool _benchTouched, _settingBench;

    public ObservableCollection<KindChip> Chips { get; } = new();
    public ObservableCollection<SafetyIssue> Issues { get; } = new();
    public ObservableCollection<string> PlanReasons { get; } = new();
    public ICollectionView? Items => _view;

    public DriveProfile? SourceDrive => Batch?.Source ?? EarlySource;
    public DriveProfile? TargetDrive => Batch?.Target ?? EarlyTarget;
    public bool ShowContent => Batch is not null || EarlyTarget is not null;
    public bool ShowSpinner => IsLoading && !ShowContent;
    public string PlanText => !_applyTuning ? "Your own settings (auto-tune off)"
        : Batch is null ? "Picked when the comparison is done" : Batch.Plan.Setting.Describe();
    public string PlanSourceText => Batch is null ? "Thread count depends on the file sizes." : Batch.Plan.Source switch
    {
        TuneSource.Cache => "Remembered for these drives",
        TuneSource.Benchmark => "Benchmarked",
        _ => "Based on the detected hardware",
    };
    public bool CanBenchmark => Batch is null
        ? _applyTuning && AppServices.Config.Settings.Benchmark && LoadError is null
        : _applyTuning && Batch.Plan.BenchmarkSkipReason is null && !NothingToDo;
    public string BenchmarkNote => Batch?.Plan.Source == TuneSource.Cache
        ? (CanBenchmark ? "Using the remembered result. Tick to measure again, e.g. after changing the drive or NAS setup."
                        : "These drives were benchmarked before; using the remembered result.")
        : Batch is null && !CanBenchmark ? ""
        : Batch?.Plan.BenchmarkSkipReason ?? $"Tries a few settings on a sample of your files for up to {AppServices.Config.Settings.BenchmarkSeconds} s, then copies with the fastest.";
    public string EstimateText
    {
        get
        {
            if (Batch is null) return "";
            if (Batch.AllInstantRenames) return "Instant (same drive: folders are just moved)";
            var t = Batch.Plan.Estimate(Batch.BytesToCopy);
            return t is null ? "" : $"about {Format.Duration(t.Value)} at ~{Batch.Plan.EstimatedMBps:0} MB/s";
        }
    }
    public string TotalText => Batch is null ? (IsLoading ? "Comparing source and target…" : "") : $"{Format.Count(Batch.FilesToCopy)} files · {Format.Bytes(Batch.BytesToCopy)} to {(_op == Operation.Move ? "move" : "copy")}";
    public string CommandText => Batch is null ? "" : string.Join(Environment.NewLine, Batch.Items.Select(i =>
        i.Job.CanRename ? $"rem instant move (rename): {i.Job.Command.Source} -> {i.Job.Command.Target}"
                        : CommandBuilder.BuildCommandLine(EffectiveCommand(i.Job))));
    public bool Blocked => Batch?.Safety.Blocked ?? false;
    public string? RequiredWord => Batch?.Safety.TypedConfirmation;
    public bool NeedsTypedConfirm => RequiredWord is not null;
    public bool HasDeletes => Batch is not null && Batch.AllChanges.Any(c => c.Kind is ChangeKind.Delete or ChangeKind.DeleteFolder);
    public bool NothingToDo => Batch is not null && !Blocked && Batch.FilesToCopy == 0 && !HasDeletes && !Batch.AllInstantRenames
                               && !Batch.AllChanges.Any(c => c.Kind == ChangeKind.NewFolder);
    public bool CanStart => IsLoading
        ? LoadError is null
        : Batch is not null && !Blocked && !NothingToDo
          && (RequiredWord is null || string.Equals(ConfirmText.Trim(), RequiredWord, StringComparison.Ordinal));
    private string Verb => _op switch
    {
        Operation.Move => "Move",
        Operation.Mirror => HasDeletes ? "Mirror and delete" : "Mirror",
        _ => "Copy",
    };
    public string StartLabel => !IsLoading ? Verb : StartWhenReady ? "Don't start" : $"{Verb} when ready";
    public string FooterText => AutoStartNote
        ?? (IsLoading && StartWhenReady ? "Starts by itself when the comparison is done, unless something needs a look."
            : IsLoading ? "Nothing has been changed yet. You can already decide: it starts as soon as the comparison is done."
            : "Nothing has been changed yet.");

    private RoboCommand EffectiveCommand(Job job)
    {
        var cmd = job.Command.Clone();
        if (_applyTuning && Batch is not null) Batch.Plan.Setting.ApplyTo(cmd.Options);
        return cmd;
    }

    public async Task LoadAsync()
    {
        try
        {
            var progress = new Progress<string>(s => Status = s);
            var ui = SynchronizationContext.Current;
            void Drives(DriveProfile s, DriveProfile t) => ui?.Post(_ => { EarlySource = s; EarlyTarget = t; }, null);
            var b = await BatchPlanner.PrepareAsync(_jobs, _op, AppServices.Config, AppServices.Tuner, progress, _cts.Token, Drives);
            b.ApplyTuning = _applyTuning;
            Batch = b;
            IsLoading = false;
            if (StartWhenReady)
            {
                StartWhenReady = false;
                bool needsLook = Issues.Any(i => i.Severity >= Severity.Warning) || NeedsTypedConfirm || HasDeletes;
                if (CanStart && !needsLook) { Start(); return; }
                if (!NothingToDo) AutoStartNote = "Didn't start by itself: please look at the notes above first.";
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e)
        {
            LoadError = e.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnBatchChanged(BatchPreview? value)
    {
        Chips.Clear();
        Issues.Clear();
        PlanReasons.Clear();
        if (value is null) return;

        var all = value.AllChanges.ToList();
        void Chip(ChangeKind k, string label, Func<PlannedChange, bool>? extra = null)
        {
            var items = all.Where(c => c.Kind == k || (extra?.Invoke(c) ?? false)).ToList();
            if (items.Count > 0) Chips.Add(new KindChip(k, label, items.Count, items.Sum(c => c.Size)));
        }
        Chips.Add(new KindChip(null, "All", all.Count, 0));
        Chip(ChangeKind.New, "New");
        Chip(ChangeKind.Update, "Updated");
        Chip(ChangeKind.OverwriteNewer, "Overwrites newer");
        Chip(ChangeKind.Delete, "Deleted", c => c.Kind == ChangeKind.DeleteFolder);
        Chip(ChangeKind.NewFolder, "New folders");
        Chip(ChangeKind.ExtraKept, "Only in target (kept)");

        foreach (var i in value.Safety.Issues.OrderByDescending(i => i.Severity)) Issues.Add(i);
        foreach (var r in value.Plan.Reasons) PlanReasons.Add(r);

        _view = CollectionViewSource.GetDefaultView(all);
        _view.Filter = Filter;
        OnPropertyChanged(nameof(Items));

        _settingBench = true;
        RunBenchmark = _benchTouched
            ? RunBenchmark && CanBenchmark
            : CanBenchmark && AppServices.Config.Settings.Benchmark && Batch?.Plan.Source != TuneSource.Cache;
        _settingBench = false;
        foreach (var p in new[]
                 {
                     nameof(SourceDrive), nameof(TargetDrive), nameof(PlanText), nameof(PlanSourceText), nameof(CanBenchmark),
                     nameof(BenchmarkNote), nameof(EstimateText), nameof(TotalText), nameof(CommandText), nameof(Blocked),
                     nameof(RequiredWord), nameof(NeedsTypedConfirm), nameof(HasDeletes), nameof(NothingToDo), nameof(CanStart), nameof(StartLabel),
                     nameof(ShowContent), nameof(ShowSpinner),
                 })
            OnPropertyChanged(p);
        StartCommand.NotifyCanExecuteChanged();
    }

    private bool Filter(object o)
    {
        var c = (PlannedChange)o;
        if (FilterKind is { } k)
        {
            if (k == ChangeKind.Delete ? c.Kind is not (ChangeKind.Delete or ChangeKind.DeleteFolder) : c.Kind != k) return false;
        }
        return Search.Length == 0 || c.RelativePath.IndexOf(Search, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    partial void OnFilterKindChanged(ChangeKind? value) => _view?.Refresh();
    partial void OnSearchChanged(string value) => _view?.Refresh();
    partial void OnIsLoadingChanged(bool value)
    {
        foreach (var p in new[] { nameof(CanStart), nameof(StartLabel), nameof(FooterText), nameof(ShowSpinner), nameof(CanBenchmark), nameof(BenchmarkNote), nameof(TotalText) })
            OnPropertyChanged(p);
        StartCommand.NotifyCanExecuteChanged();
    }
    partial void OnStartWhenReadyChanged(bool value) { OnPropertyChanged(nameof(StartLabel)); OnPropertyChanged(nameof(FooterText)); }
    partial void OnAutoStartNoteChanged(string? value) => OnPropertyChanged(nameof(FooterText));
    partial void OnLoadErrorChanged(string? value) { OnPropertyChanged(nameof(CanStart)); StartCommand.NotifyCanExecuteChanged(); }
    partial void OnRunBenchmarkChanged(bool value) { if (!_settingBench) _benchTouched = true; }
    partial void OnEarlyTargetChanged(DriveProfile? value)
    {
        foreach (var p in new[] { nameof(SourceDrive), nameof(TargetDrive), nameof(ShowContent), nameof(ShowSpinner) })
            OnPropertyChanged(p);
        if (!_benchTouched) { _settingBench = true; RunBenchmark = CanBenchmark; _settingBench = false; }
    }
    partial void OnConfirmTextChanged(string value) { OnPropertyChanged(nameof(CanStart)); StartCommand.NotifyCanExecuteChanged(); }

    [RelayCommand]
    private void SelectChip(KindChip chip) => FilterKind = chip.Kind;

    [RelayCommand]
    private void Back()
    {
        _cts.Cancel();
        _main.GoHome();
    }

    /// <summary>Adds the issue's switch to every job and runs the preview again.</summary>
    [RelayCommand]
    private async Task ApplyFix(SafetyIssue issue)
    {
        if (issue.FixSwitch is not { } sw || IsLoading) return;
        foreach (var j in _jobs) j.Command.Options.Flag(sw, true);
        Batch = null;
        LoadError = null;
        AutoStartNote = null;
        Status = $"Checking again with {sw}…";
        IsLoading = true;
        await LoadAsync();
    }

    [RelayCommand]
    private void CopyCommand()
    {
        try { Clipboard.SetText(CommandText); } catch (Exception) { }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (IsLoading) { StartWhenReady = !StartWhenReady; return; }
        if (Batch is null) return;
        _main.StartRun(Batch, RunBenchmark && CanBenchmark, _jobs);
    }
}
