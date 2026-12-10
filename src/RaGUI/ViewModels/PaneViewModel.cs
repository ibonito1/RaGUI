using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaGUI.Core;
using Wpf.Ui.Controls;

namespace RaGUI.ViewModels;

public sealed class EntryItem
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public bool IsDir { get; init; }
    public bool IsParent { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public SymbolRegular Icon => IsParent ? SymbolRegular.ArrowUp24 : IsDir ? SymbolRegular.Folder24 : SymbolRegular.Document24;
    public string SizeText => IsDir ? "" : Format.Bytes(Size);
    public string ModifiedText => IsParent ? "" : Modified.ToString("g");
}

/// <summary>One side of the dual-pane browser.</summary>
public partial class PaneViewModel : ObservableObject
{
    private readonly Action _changed;

    public PaneViewModel(string initial, Action changed)
    {
        _changed = changed;
        Drives = new ObservableCollection<string>(DriveInfo.GetDrives().Select(d => d.Name));
        path = initial;
        pathInput = initial;
        _ = LoadAsync();
    }

    public ObservableCollection<string> Drives { get; }
    public ObservableCollection<EntryItem> Entries { get; } = new();
    public List<EntryItem> Selected { get; } = new();

    [ObservableProperty] private string path;
    [ObservableProperty] private string pathInput = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private bool isActive;

    public string? SelectedDrive
    {
        get => Drives.FirstOrDefault(d => Path.StartsWith(d, StringComparison.OrdinalIgnoreCase));
        set { if (value is not null && !Path.StartsWith(value, StringComparison.OrdinalIgnoreCase)) Navigate(value); }
    }

    partial void OnPathChanged(string value)
    {
        PathInput = value;
        OnPropertyChanged(nameof(SelectedDrive));
        _ = LoadAsync();
        _changed();
    }

    public void Navigate(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return;
        p = p.Trim().Trim('"');
        if (p.Length == 2 && p[1] == ':') p += "\\";
        if (!Directory.Exists(p))
        {
            Status = "Folder not found";
            return;
        }
        Path = p;
    }

    [RelayCommand] private void Go() => Navigate(PathInput);

    [RelayCommand]
    private void Up()
    {
        var parent = System.IO.Path.GetDirectoryName(Path.TrimEnd('\\'));
        if (!string.IsNullOrEmpty(parent)) Navigate(parent!);
        else if (Path.Length > 3) Navigate(System.IO.Path.GetPathRoot(Path)!);
    }

    [RelayCommand]
    public void Refresh() => _ = LoadAsync();

    public void Open(EntryItem e)
    {
        if (e.IsParent) Up();
        else if (e.IsDir) Navigate(e.FullPath);
    }

    public void SetSelection(IEnumerable<EntryItem> items)
    {
        Selected.Clear();
        Selected.AddRange(items.Where(i => !i.IsParent));
        _changed();
    }

    private async Task LoadAsync()
    {
        var p = Path;
        Status = "Loading…";
        List<EntryItem> items;
        try
        {
            items = await Task.Run(() =>
            {
                var di = new DirectoryInfo(p);
                var list = new List<EntryItem>();
                if (di.Parent is not null) list.Add(new EntryItem { Name = "..", FullPath = di.Parent.FullName, IsDir = true, IsParent = true });
                foreach (var d in di.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                    if ((d.Attributes & FileAttributes.Hidden) == 0 || (d.Attributes & FileAttributes.System) == 0)
                        list.Add(new EntryItem { Name = d.Name, FullPath = d.FullName, IsDir = true, Modified = d.LastWriteTime });
                foreach (var f in di.EnumerateFiles().OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                    list.Add(new EntryItem { Name = f.Name, FullPath = f.FullName, Size = f.Length, Modified = f.LastWriteTime });
                return list;
            });
        }
        catch (Exception e)
        {
            Status = e.Message;
            return;
        }
        if (p != Path) return; // navigated away meanwhile
        Entries.Clear();
        foreach (var i in items) Entries.Add(i);
        Selected.Clear();
        int dirs = items.Count(i => i.IsDir && !i.IsParent), files = items.Count(i => !i.IsDir);
        Status = $"{dirs} folders · {files} files · {Format.Bytes(items.Where(i => !i.IsDir).Sum(i => i.Size))}";
    }
}
