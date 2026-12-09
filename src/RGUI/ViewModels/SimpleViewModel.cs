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
using RGUI.Core;
using RGUI.Core.Config;
using RGUI.Core.Hardware;
using RGUI.Core.Jobs;
using RGUI.Infrastructure;
using RGUI.Services;
using Wpf.Ui.Controls;

namespace RGUI.ViewModels;

public sealed class SourceItem
{
    public SourceItem(string path)
    {
        Path = path;
        IsFolder = Directory.Exists(path);
        Name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
        if (string.IsNullOrEmpty(Name)) Name = path;
        try { Detail = IsFolder ? System.IO.Path.GetDirectoryName(path.TrimEnd('\\')) ?? path : Format.Bytes(new FileInfo(path).Length); }
        catch (Exception) { Detail = ""; }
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

    public string FreeSpaceText => TargetDrive is { TotalBytes: > 0 } d ? $"{Format.Bytes(d.FreeBytes)} free of {Format.Bytes(d.TotalBytes)}" : "";
    public double TargetUsedFraction => TargetDrive is { TotalBytes: > 0 } d ? 1 - (double)d.FreeBytes / d.TotalBytes : 0;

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
