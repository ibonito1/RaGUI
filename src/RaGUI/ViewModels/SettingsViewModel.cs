using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaGUI.Core.Config;
using RaGUI.Core.Hardware;
using RaGUI.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace RaGUI.ViewModels;

public sealed class CacheRow
{
    public CacheRow(TuneCacheEntry e) => Entry = e;
    public TuneCacheEntry Entry { get; }
    public string Route => $"{Entry.SourceLabel}  →  {Entry.TargetLabel}";
    public string Detail
    {
        get
        {
            var parts = new System.Collections.Generic.List<string> { Entry.Setting.Describe() };
            if (Entry.BenchMBps > 0) parts.Add($"benchmark {Entry.BenchMBps:0} MB/s on {Entry.Measured:d}");
            if (Entry.RunMBps.Count > 0) parts.Add($"real copies avg {Entry.RunMBps.Average():0} MB/s ({Entry.RunMBps.Count})");
            return string.Join(" · ", parts);
        }
    }
}

public partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private Settings S => AppServices.Config.Settings;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        theme = S.Theme;
        autoTune = S.AutoTune;
        benchmark = S.Benchmark;
        benchmarkSeconds = S.BenchmarkSeconds;
        benchmarkMinGb = Math.Round(S.BenchmarkMinBytes / (double)(1L << 30), 1);
        deleteConfirmThreshold = S.DeleteConfirmThreshold;
        alwaysPreview = S.AlwaysPreview;
        fft = S.DefaultOptions.IsSet("/FFT");
        skipLinks = S.DefaultOptions.IsSet("/XJ");
        retries = S.DefaultOptions.GetInt("/R") ?? 2;
        waitSeconds = S.DefaultOptions.GetInt("/W") ?? 2;
        foreach (var e in AppServices.Config.TuneCache) Cache.Add(new CacheRow(e));
        _ = LoadDrivesAsync();
    }

    public string[] Themes { get; } = { "System", "Light", "Dark" };
    public ObservableCollection<CacheRow> Cache { get; } = new();
    public ObservableCollection<DriveProfile> Drives { get; } = new();

    [ObservableProperty] private string theme;
    [ObservableProperty] private bool autoTune;
    [ObservableProperty] private bool benchmark;
    [ObservableProperty] private double benchmarkSeconds;
    [ObservableProperty] private double benchmarkMinGb;
    [ObservableProperty] private double deleteConfirmThreshold;
    [ObservableProperty] private bool alwaysPreview;
    [ObservableProperty] private bool fft;
    [ObservableProperty] private bool skipLinks;
    [ObservableProperty] private double retries;
    [ObservableProperty] private double waitSeconds;
    [ObservableProperty] private bool drivesLoading = true;

    public string ConfigLocation => AppServices.Config.IsPortable
        ? $"Portable: {AppServices.Config.Path}"
        : $"{AppServices.Config.Path} (the folder next to RaGUI.exe isn't writable)";
    public string RobocopyVersion => $"robocopy {AppServices.Caps.Version} · {AppServices.Caps.Switches.Count} switches";
    public string Version => $"RaGUI (Robocopy auto GUI) {typeof(SettingsViewModel).Assembly.GetName().Version}";

    private async Task LoadDrivesAsync()
    {
        var list = await Task.Run(DriveProbe.ProbeAllDrives);
        foreach (var d in list) Drives.Add(d);
        DrivesLoading = false;
    }

    partial void OnThemeChanged(string value)
    {
        S.Theme = value;
        App.ApplyTheme(value);
        Save();
    }

    partial void OnAutoTuneChanged(bool value) { S.AutoTune = value; Save(); }
    partial void OnBenchmarkChanged(bool value) { S.Benchmark = value; Save(); }
    partial void OnBenchmarkSecondsChanged(double value) { S.BenchmarkSeconds = (int)Math.Max(5, Math.Min(120, value)); Save(); }
    partial void OnBenchmarkMinGbChanged(double value) { S.BenchmarkMinBytes = (long)(Math.Max(0, value) * (1L << 30)); Save(); }
    partial void OnDeleteConfirmThresholdChanged(double value) { S.DeleteConfirmThreshold = (int)Math.Max(1, value); Save(); }
    partial void OnAlwaysPreviewChanged(bool value) { S.AlwaysPreview = value; Save(); }
    partial void OnFftChanged(bool value) { S.DefaultOptions.Flag("/FFT", value); Save(); }
    partial void OnSkipLinksChanged(bool value) { S.DefaultOptions.Flag("/XJ", value); Save(); }
    partial void OnRetriesChanged(double value) { S.DefaultOptions.Set("/R", (int)Math.Max(0, value)); Save(); }
    partial void OnWaitSecondsChanged(double value) { S.DefaultOptions.Set("/W", (int)Math.Max(0, value)); Save(); }

    private static void Save() => AppServices.Config.TrySave();

    [RelayCommand]
    private void Forget(CacheRow row)
    {
        AppServices.Tuner.Forget(row.Entry.Key);
        Cache.Remove(row);
    }

    [RelayCommand]
    private void OpenConfigFolder()
    {
        var dir = Path.GetDirectoryName(AppServices.Config.Path);
        if (dir is not null) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void Back() => _main.GoHome();
}
