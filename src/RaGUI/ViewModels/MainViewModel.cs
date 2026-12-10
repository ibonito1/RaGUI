using System.Collections.Generic;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaGUI.Core.Jobs;
using RaGUI.Services;

namespace RaGUI.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public MainViewModel()
    {
        Simple = new SimpleViewModel(this);
        Advanced = new AdvancedViewModel(this);
        isAdvanced = AppServices.Config.Settings.Mode == "Advanced";
        currentPage = isAdvanced ? Advanced : Simple;
    }

    public SimpleViewModel Simple { get; }
    public AdvancedViewModel Advanced { get; }

    [ObservableProperty] private object currentPage;
    [ObservableProperty] private bool isAdvanced;

    // Taskbar progress, mirrored by the window.
    [ObservableProperty] private TaskbarItemProgressState taskbarState = TaskbarItemProgressState.None;
    [ObservableProperty] private double taskbarValue;

    public bool IsHome => CurrentPage == Simple || CurrentPage == Advanced;
    public bool IsRunning => CurrentPage is RunViewModel { IsRunning: true };
    public bool CanNavigate => !IsRunning;

    // Which icon in the rail is lit. Preview and run pages belong to the mode that started them.
    public bool IsSettingsActive => CurrentPage is SettingsViewModel;
    public bool IsSimpleActive => !IsSettingsActive && !IsAdvanced;
    public bool IsAdvancedActive => !IsSettingsActive && IsAdvanced;

    partial void OnCurrentPageChanged(object value)
    {
        OnPropertyChanged(nameof(IsHome));
        NotifyRunningChanged();
        NotifyRail();
    }

    partial void OnIsAdvancedChanged(bool value)
    {
        AppServices.Config.Settings.Mode = value ? "Advanced" : "Simple";
        AppServices.Config.TrySave();
        NotifyRail();
    }

    private void NotifyRail()
    {
        OnPropertyChanged(nameof(IsSettingsActive));
        OnPropertyChanged(nameof(IsSimpleActive));
        OnPropertyChanged(nameof(IsAdvancedActive));
    }

    [RelayCommand]
    private void ShowSimple()
    {
        if (IsRunning) return;
        IsAdvanced = false;
        GoHome();
    }

    [RelayCommand]
    private void ShowAdvanced()
    {
        if (IsRunning) return;
        IsAdvanced = true;
        GoHome();
    }

    [RelayCommand]
    public void GoHome()
    {
        TaskbarState = TaskbarItemProgressState.None;
        CurrentPage = IsAdvanced ? Advanced : Simple;
    }

    public PreviewViewModel ShowPreview(IReadOnlyList<Job> jobs, Operation op, bool applyTuning)
    {
        var vm = new PreviewViewModel(this, jobs, op, applyTuning);
        CurrentPage = vm;
        _ = vm.LoadAsync();
        return vm;
    }

    public RunViewModel StartRun(BatchPreview batch, bool benchmark, IReadOnlyList<Job> jobs)
    {
        var vm = new RunViewModel(this, batch, benchmark, jobs);
        CurrentPage = vm;
        _ = vm.StartAsync();
        return vm;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (IsRunning) return;
        CurrentPage = new SettingsViewModel(this);
    }

    public void NotifyRunningChanged()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanNavigate));
    }
}
