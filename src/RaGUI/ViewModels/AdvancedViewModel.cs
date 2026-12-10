using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RaGUI.Core.Jobs;
using RaGUI.Core.Robocopy;
using RaGUI.Services;

namespace RaGUI.ViewModels;

/// <summary>
/// Total Commander–style dual pane. What you see in the command box is what runs: left folder → right folder
/// with the options below. F5/F6/Mirror use the current selection (or the whole folder if nothing is selected).
/// </summary>
public partial class AdvancedViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly RoboOptions _options;
    private bool _suspend;

    public AdvancedViewModel(MainViewModel main)
    {
        _main = main;
        _options = AppServices.Config.Settings.DefaultOptions.Clone();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var firstOther = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.DriveType == DriveType.Fixed && !home.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase))?.Name ?? home;
        Left = new PaneViewModel(home, OnChanged) { IsActive = true };
        Right = new PaneViewModel(firstOther, OnChanged);

        foreach (var def in OptionCatalog.All.Where(d => !d.Reserved))
            if (AppServices.Caps.Supports(def))
                Options.Add(new OptionItemViewModel(def, _options, OnOptionChanged));
        OptionsView = CollectionViewSource.GetDefaultView(Options);
        OptionsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(OptionItemViewModel.Category)));
        OptionsView.Filter = o => OptionMatches((OptionItemViewModel)o);
        autoTune = AppServices.Config.Settings.AutoTune;
        UpdateCommand();
    }

    public PaneViewModel Left { get; }
    public PaneViewModel Right { get; }
    public ObservableCollection<OptionItemViewModel> Options { get; } = new();
    public ICollectionView OptionsView { get; }

    [ObservableProperty] private string optionSearch = "";
    [ObservableProperty] private bool showOnlySet;
    [ObservableProperty] private bool autoTune;
    [ObservableProperty] private string commandText = "";
    [ObservableProperty] private string? message;
    [ObservableProperty] private bool hasDestructive;

    public string SelectionText
    {
        get
        {
            var src = Active;
            return src.Selected.Count == 0
                ? $"Whole folder: {src.Path}"
                : $"{src.Selected.Count} selected in {src.Path}";
        }
    }

    private PaneViewModel Active => Right.IsActive ? Right : Left;
    private PaneViewModel Other => Right.IsActive ? Left : Right;

    public void Activate(PaneViewModel pane)
    {
        Left.IsActive = pane == Left;
        Right.IsActive = pane == Right;
        UpdateCommand();
    }

    private bool OptionMatches(OptionItemViewModel o)
    {
        if (ShowOnlySet && !o.IsOn) return false;
        var q = OptionSearch.Trim();
        return q.Length == 0 || o.Switch.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                             || o.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                             || o.Help.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    partial void OnOptionSearchChanged(string value) => OptionsView.Refresh();
    partial void OnShowOnlySetChanged(bool value) => OptionsView.Refresh();
    partial void OnAutoTuneChanged(bool value) => UpdateCommand();

    private void OnChanged()
    {
        OnPropertyChanged(nameof(SelectionText));
        UpdateCommand();
    }

    private void OnOptionChanged()
    {
        if (_suspend) return;
        _suspend = true;
        foreach (var o in Options) o.Refresh(); // exclusive groups may have cleared others
        _suspend = false;
        if (ShowOnlySet) OptionsView.Refresh();
        UpdateCommand();
    }

    /// <summary>The folder → folder command shown in the box (active pane → other pane).</summary>
    public RoboCommand CurrentCommand() => new()
    {
        Source = Active.Path,
        Target = Other.Path,
        Options = _options.Clone(),
    };

    private void UpdateCommand()
    {
        CommandText = CommandBuilder.BuildCommandLine(CurrentCommand());
        HasDestructive = _options.DeletesInTarget;
    }

    // ---------- Actions ----------

    [RelayCommand] private void CopySelection() => StartOp(Operation.Copy);
    [RelayCommand] private void MoveSelection() => StartOp(Operation.Move);
    [RelayCommand] private void MirrorFolder() => StartOp(Operation.Mirror);

    private void StartOp(Operation op)
    {
        var target = Other.Path;
        IReadOnlyList<string> items = Active.Selected.Count > 0 ? Active.Selected.Select(s => s.FullPath).ToList() : new[] { Active.Path };
        // Whole folder (nothing selected): merge its contents into the other pane's folder.
        bool merge = Active.Selected.Count == 0;
        var jobs = JobPlanner.Plan(items, target, op, _options, merge);
        if (jobs.Count == 0) return;
        _main.ShowPreview(jobs, op, AutoTune);
    }

    /// <summary>Runs exactly the command in the box.</summary>
    [RelayCommand]
    private void RunCommand()
    {
        var cmd = CurrentCommand();
        var op = cmd.Options.IsMirror ? Operation.Mirror : cmd.Options.MovesSource ? Operation.Move : Operation.Copy;
        _main.ShowPreview(new[] { new Job { Command = cmd, Label = $"{cmd.Source} → {cmd.Target}" } }, op, AutoTune);
    }

    [RelayCommand]
    private void SwapPanes()
    {
        var l = Left.Path;
        Left.Navigate(Right.Path);
        Right.Navigate(l);
    }

    [RelayCommand]
    private void SameFolder() => Other.Navigate(Active.Path);

    [RelayCommand]
    private void CopyCommandText()
    {
        try { Clipboard.SetText(CommandText); Message = "Command copied."; } catch (Exception) { }
    }

    [RelayCommand]
    private void Export(string kind)
    {
        var ps = kind == "ps1";
        var dlg = new SaveFileDialog
        {
            Title = "Export robocopy command",
            FileName = ps ? "robocopy-job.ps1" : "robocopy-job.bat",
            Filter = ps ? "PowerShell script (*.ps1)|*.ps1" : "Batch file (*.bat)|*.bat",
        };
        if (dlg.ShowDialog(Application.Current.MainWindow) != true) return;
        var cmd = CurrentCommand();
        var text = ps ? CommandBuilder.BuildPowerShell(cmd) : CommandBuilder.BuildBatch(cmd);
        // .bat with chcp 65001 reads UTF-8 (no BOM); PowerShell 5.1 needs a BOM for non-ASCII paths.
        File.WriteAllText(dlg.FileName, text, ps ? new UTF8Encoding(true) : new UTF8Encoding(false));
        Message = $"Saved {dlg.FileName}";
    }

    [RelayCommand]
    private void PasteCommand()
    {
        string text;
        try { text = Clipboard.GetText(); } catch (Exception) { return; }
        if (string.IsNullOrWhiteSpace(text) || text.IndexOf("robocopy", StringComparison.OrdinalIgnoreCase) < 0 && !text.TrimStart().StartsWith("\"", StringComparison.Ordinal))
        {
            Message = "The clipboard doesn't contain a robocopy command.";
            return;
        }
        var r = CommandParser.Parse(text);
        _suspend = true;
        foreach (var kv in _options.Values.ToList()) _options.Remove(kv.Key);
        foreach (var kv in r.Command.Options.Values) _options.Set(kv.Key, kv.Value);
        _suspend = false;
        foreach (var o in Options) o.Refresh();
        if (Directory.Exists(r.Command.Source)) { Activate(Left); Left.Navigate(r.Command.Source); }
        if (Directory.Exists(r.Command.Target)) Right.Navigate(r.Command.Target);
        var notes = new List<string>();
        if (r.Command.Files.Count > 0) notes.Add($"file filters ({string.Join(" ", r.Command.Files)}) are not applied in this view");
        if (r.Ignored.Count > 0) notes.Add($"RaGUI manages {string.Join(" ", r.Ignored)} itself");
        if (r.Unknown.Count > 0) notes.Add($"not recognised: {string.Join(" ", r.Unknown)}");
        notes.AddRange(r.Warnings);
        Message = "Command loaded." + (notes.Count > 0 ? " Note: " + string.Join("; ", notes) + "." : "");
        UpdateCommand();
    }

    [RelayCommand]
    private void ResetOptions()
    {
        _suspend = true;
        foreach (var kv in _options.Values.ToList()) _options.Remove(kv.Key);
        foreach (var kv in AppServices.Config.Settings.DefaultOptions.Values) _options.Set(kv.Key, kv.Value);
        _suspend = false;
        foreach (var o in Options) o.Refresh();
        UpdateCommand();
    }
}
