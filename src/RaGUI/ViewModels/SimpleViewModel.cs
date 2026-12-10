using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RaGUI.Core;
using RaGUI.Core.Config;
using RaGUI.Core.Hardware;
using RaGUI.Core.Jobs;
using RaGUI.Infrastructure;
using RaGUI.Services;
using Wpf.Ui.Controls;

namespace RaGUI.ViewModels;

public sealed class SourceItem
{
    public SourceItem(string path)
    {
        Path = path;
        IsFolder = Directory.Exists(path);
        Name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
        if (string.IsNullOrEmpty(Name)) Name = path;
        var parent = System.IO.Path.GetDirectoryName(path.TrimEnd('\\')) ?? path;
        try { Detail = IsFolder ? $"Folder in {parent}" : $"{Format.Bytes(new FileInfo(path).Length)} · {parent}"; }
        catch (Exception) { Detail = parent; }
    }

    public string Path { get; }
    public string Name { get; }
    public string Detail { get; }
    public bool IsFolder { get; }
    public SymbolRegular Icon => IsFolder ? SymbolRegular.Folder24 : SymbolRegular.Document24;
}

public partial class SimpleViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _probeCts;

    public SimpleViewModel(MainViewModel main)
    {
        _main = main;
        Sources.CollectionChanged += OnSourcesChanged;
        foreach (var r in AppServices.Config.Recent) Recent.Add(r);
    }

    public ObservableCollection<SourceItem> Sources { get; } = new();
    public ObservableCollection<RecentPair> Recent { get; } = new();

    [ObservableProperty] private string target = "";
    [ObservableProperty] private Operation operation = Operation.Copy;
    [ObservableProperty] private bool skipOlder;
    [ObservableProperty] private bool mergeContents;

    [ObservableProperty] private DriveProfile? sourceDrive;
    [ObservableProperty] private DriveProfile? targetDrive;
    [ObservableProperty] private bool isProbing;
    [ObservableProperty] private string routeHint = "Add what you want to copy, and where it should go.";

    public bool HasSources => Sources.Count > 0;
    public bool HasTarget => !string.IsNullOrWhiteSpace(Target);
    public bool CanStart => HasSources && HasTarget;
    public bool HasSingleFolder => Sources.Count == 1 && Sources[0].IsFolder;

    public string SourceSummary => Sources.Count switch
    {
        0 => "",
        1 => Sources[0].Path,
        _ => $"{Sources.Count} items",
    };

    public string StartLabel => Operation switch
    {
        Operation.Move => "Preview & move",
        Operation.Mirror => "Preview & mirror",
        _ => "Preview & copy",
    };

    public string OperationHint => Operation switch
    {
        Operation.Move => "Copies, then removes the originals. On the same drive, folders are moved instantly.",
        Operation.Mirror => "Makes the target an exact copy: files that aren't in the source get DELETED from the target.",
        _ => "Copies new and changed files. Nothing in the target is deleted.",
    };

    /// <summary>Where a single dropped folder will end up, e.g. "E:\Backup\Photos".</summary>
    public string ResultPath
    {
        get
        {
            if (!HasTarget || !HasSources) return "";
            if (HasSingleFolder && !MergeContents)
            {
                var name = Path.GetFileName(Sources[0].Path.TrimEnd('\\'));
                return string.IsNullOrEmpty(name) ? Target : Path.Combine(Target, name);
            }
            return Target;
        }
    }

    public string FreeSpaceText => TargetDrive is { TotalBytes: > 0 } d ? $"{Format.Bytes(d.FreeBytes)} of {Format.Bytes(d.TotalBytes)}" : "";
    public double TargetUsedFraction => TargetDrive is { TotalBytes: > 0 } d ? 1 - (double)d.FreeBytes / d.TotalBytes : 0;

    // Drive header rows of the From / To cards.
    public SymbolRegular SourceIcon => SourceDrive is { } d ? DeviceClassToSymbolConverter.Symbol(d.Class) : SymbolRegular.Folder24;
    public SymbolRegular TargetIcon => TargetDrive is { } d ? DeviceClassToSymbolConverter.Symbol(d.Class) : SymbolRegular.FolderOpen24;
    public string SourceTitle => SourceDrive is { } d ? d.Class.DisplayName() : HasSources ? "Reading drive…" : "Nothing added yet";
    public string SourceDetail => SourceDrive is { } d ? DriveLine(d) : "Drop files or folders anywhere in this window";
    public string TargetTitle => TargetDrive is { } d ? d.Class.DisplayName() : HasTarget ? "Reading drive…" : "No folder yet";
    public string TargetDetail => TargetDrive is { } d ? DriveLine(d) : "Drop a folder on this card, or choose one";

    /// <summary>A rough expectation for the pair, from the slower of the two drive types.</summary>
    public string SpeedHint
    {
        get
        {
            if (SourceDrive is null || TargetDrive is null) return "";
            var mbps = Math.Min(SourceDrive.Class.TypicalMBps(), TargetDrive.Class.TypicalMBps());
            return mbps > 0 ? $"≈ {mbps:0} MB/s" : "";
        }
    }

    public bool Tune
    {
        get => AppServices.Config.Settings.AutoTune;
        set
        {
            if (AppServices.Config.Settings.AutoTune == value) return;
            AppServices.Config.Settings.AutoTune = value;
            AppServices.Config.TrySave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(TuneHint));
            OnPropertyChanged(nameof(PlanHint));
        }
    }

    public string TuneHint => !Tune ? "Use your default robocopy options as they are"
        : AppServices.Config.Settings.Benchmark ? "Pick threads for these drives; benchmark big jobs first"
        : "Pick threads and buffering for these drives";

    public string PlanHint => !CanStart ? "Add something to copy and a target folder"
        : SourceDrive is not null && TargetDrive is not null
            ? $"{SourceDrive.Class.DisplayName()} → {TargetDrive.Class.DisplayName()}" + (Tune ? " · tuned for this pair" : "")
            : "Reading drives…";

    private static string DriveLine(DriveProfile d)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (d.IsNetwork)
        {
            if (d.Server is not null) parts.Add(d.Server);
            if (d.LinkSpeedBitsPerSec > 0) parts.Add((d.Wireless ? "Wi-Fi " : "Ethernet ") + DriveProfile.FormatLink(d.LinkSpeedBitsPerSec));
        }
        else
        {
            if (d.VolumeRoot.Length > 0) parts.Add(d.VolumeRoot.TrimEnd('\\'));
            if (!string.IsNullOrWhiteSpace(d.Model)) parts.Add(d.Model.Trim());
        }
        if (!string.IsNullOrWhiteSpace(d.FileSystem)) parts.Add(d.FileSystem);
        return string.Join(" · ", parts);
    }

    partial void OnSourceDriveChanged(DriveProfile? value) => NotifyDrives();
    partial void OnTargetDriveChanged(DriveProfile? value) => NotifyDrives();

    private void NotifyDrives()
    {
        OnPropertyChanged(nameof(SourceIcon));
        OnPropertyChanged(nameof(TargetIcon));
        OnPropertyChanged(nameof(SourceTitle));
        OnPropertyChanged(nameof(SourceDetail));
        OnPropertyChanged(nameof(TargetTitle));
        OnPropertyChanged(nameof(TargetDetail));
        OnPropertyChanged(nameof(SpeedHint));
        OnPropertyChanged(nameof(PlanHint));
    }

    partial void OnTargetChanged(string value)
    {
        NotifyState();
        _ = ProbeAsync();
    }

    partial void OnOperationChanged(Operation value)
    {
        OnPropertyChanged(nameof(StartLabel));
        OnPropertyChanged(nameof(OperationHint));
    }

    partial void OnMergeContentsChanged(bool value) => OnPropertyChanged(nameof(ResultPath));

    private void OnSourcesChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        NotifyState();
        _ = ProbeAsync();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(HasSingleFolder));
        OnPropertyChanged(nameof(SourceSummary));
        OnPropertyChanged(nameof(ResultPath));
        NotifyDrives();
        StartCommand.NotifyCanExecuteChanged();
    }

    private async Task ProbeAsync()
    {
        _probeCts?.Cancel();
        var cts = _probeCts = new CancellationTokenSource();
        var src = Sources.FirstOrDefault()?.Path;
        var dst = Target;
        IsProbing = true;
        try
        {
            await Task.Delay(150, cts.Token); // debounce
            var s = src is null ? null : await Task.Run(() => DriveProbe.Probe(src), cts.Token);
            var d = string.IsNullOrWhiteSpace(dst) ? null : await Task.Run(() => DriveProbe.Probe(dst), cts.Token);
            if (cts.IsCancellationRequested) return;
            SourceDrive = s;
            TargetDrive = d;
            RouteHint = s is not null && d is not null
                ? s.SharesDiskWith(d) ? "Same physical drive on both sides." : $"{s.Class.DisplayName()} → {d.Class.DisplayName()}"
                : s is null ? "Add what you want to copy." : "Now choose where it should go.";
            OnPropertyChanged(nameof(FreeSpaceText));
            OnPropertyChanged(nameof(TargetUsedFraction));
        }
        catch (OperationCanceledException) { }
        catch (Exception) { RouteHint = "Couldn't read drive details."; }
        finally
        {
            if (cts == _probeCts) IsProbing = false;
        }
    }

    public void AddSources(params string[] paths)
    {
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p) || !(File.Exists(p) || Directory.Exists(p))) continue;
            if (Sources.Any(x => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            Sources.Add(new SourceItem(p));
        }
    }

    public void SetTargetFromDrop(string[] paths)
    {
        var p = paths.FirstOrDefault();
        if (p is null) return;
        Target = Directory.Exists(p) ? p : Path.GetDirectoryName(p) ?? p;
    }

    [RelayCommand]
    private void AddFolders()
    {
        foreach (var f in FolderPicker.PickFolders(Application.Current.MainWindow, "Choose folders to copy")) AddSources(f);
    }

    [RelayCommand]
    private void AddFiles()
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Choose files to copy" };
        if (dlg.ShowDialog(Application.Current.MainWindow) == true) AddSources(dlg.FileNames);
    }

    [RelayCommand]
    private void ChooseTarget()
    {
        var f = FolderPicker.PickFolder(Application.Current.MainWindow, "Choose the target folder", HasTarget ? Target : null);
        if (f is not null) Target = f;
    }

    [RelayCommand]
    private void RemoveSource(SourceItem item) => Sources.Remove(item);

    [RelayCommand]
    private void ClearSources() => Sources.Clear();

    [RelayCommand]
    private void Swap()
    {
        if (!HasSingleFolder || !HasTarget) return;
        var oldSource = Sources[0].Path;
        var newSource = ResultPath;
        if (!Directory.Exists(newSource)) return;
        Sources.Clear();
        Sources.Add(new SourceItem(newSource));
        Target = Path.GetDirectoryName(oldSource.TrimEnd('\\')) ?? oldSource;
    }

    [RelayCommand]
    private void UseRecent(RecentPair pair)
    {
        Sources.Clear();
        AddSources(pair.Source);
        Target = pair.Target;
        // Recent pairs store the exact destination folder, so copy the contents straight into it.
        MergeContents = Directory.Exists(pair.Source);
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        var cfg = AppServices.Config;
        var baseOpts = cfg.Settings.DefaultOptions.Clone();
        baseOpts.Flag("/XO", SkipOlder);
        var jobs = JobPlanner.Plan(Sources.Select(s => s.Path), Target, Operation, baseOpts, MergeContents);
        if (jobs.Count == 0) return;

        if (Sources.Count == 1)
        {
            cfg.AddRecent(Sources[0].Path, MergeContents || !Sources[0].IsFolder ? Target : ResultPath);
            cfg.TrySave();
            Recent.Clear();
            foreach (var r in cfg.Recent) Recent.Add(r);
        }
        _main.ShowPreview(jobs, Operation, cfg.Settings.AutoTune);
    }
}
