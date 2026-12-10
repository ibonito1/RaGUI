using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RaGUI.Core.Config;
using RaGUI.Core.Jobs;
using RaGUI.Core.Native;
using RaGUI.Services;
using RaGUI.ViewModels;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace RaGUI;

public partial class App : Application
{
    private static MainWindow? _window;
    private static bool _silent;

    /// <summary>True in snapshot mode: never show dialogs.</summary>
    public static bool IsSilent => _silent;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ev) => { ev.Handled = true; Crash(ev.Exception); };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => Crash(ev.ExceptionObject as Exception);

        var args = e.Args;
        string? Arg(string name)
        {
            int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        // --config-dir lets dev snapshots use a throwaway config.
        AppServices.Init(AppConfig.Load(Arg("--config-dir")));
        if (Arg("--theme") is { } forcedTheme) AppServices.Config.Settings.Theme = forcedTheme;
        if (Arg("--mode") is { } mode) AppServices.Config.Settings.Mode = mode;

        _silent = Arg("--snap") is not null;
        var vm = new MainViewModel();
        _window = new MainWindow { DataContext = vm };
        MainWindow = _window;
        // Theme watching needs a loaded window.
        _window.Loaded += (_, _) => ApplyTheme(AppServices.Config.Settings.Theme);
        if (_silent)
        {
            // Render off-screen without stealing focus.
            _window.WindowStartupLocation = WindowStartupLocation.Manual;
            _window.Left = -20000;
            _window.Top = 0;
            _window.ShowActivated = false;
            _window.ShowInTaskbar = false;
        }
        _window.Show();

        // Developer snapshot mode: RaGUI.exe --snap out.png [--page simple|preview|run|settings|advanced] [--source X --target Y]
        if (Arg("--snap") is { } snap)
            _ = SnapAsync(vm, snap, Arg("--page") ?? "simple", Arg("--source"), Arg("--target"), Arg("--op"), Arg("--wait"), e.Args.Contains("--pause"), e.Args.Contains("--arm"));
    }

    /// <summary>
    /// Mica needs Windows 11 (build 22000+). On Windows 10 asking for it leaves the window on a slow
    /// composition path that makes dragging stutter, so there we use a plain solid background.
    /// </summary>
    public static bool IsWindows11 { get; } = ReadBuild() >= 22000;
    public static WindowBackdropType Backdrop => IsWindows11 ? WindowBackdropType.Mica : WindowBackdropType.None;

    private static int ReadBuild()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return int.TryParse(k?.GetValue("CurrentBuildNumber") as string, out var b) ? b : Environment.OSVersion.Version.Build;
        }
        catch (Exception) { return Environment.OSVersion.Version.Build; }
    }

    public static void ApplyTheme(string theme)
    {
        if (_window is null || !_window.IsLoaded) return;
        try { SystemThemeWatcher.UnWatch(_window); } catch (InvalidOperationException) { /* wasn't watched */ }
        switch (theme)
        {
            case "Light":
                ApplicationThemeManager.Apply(ApplicationTheme.Light, Backdrop, true);
                break;
            case "Dark":
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, Backdrop, true);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme(true);
                SystemThemeWatcher.Watch(_window, Backdrop, true);
                break;
        }
    }

    private static int _crashed;

    /// <summary>
    /// After an unexpected error the app's state can't be trusted, and RaGUI starts commands that can delete files.
    /// So it doesn't carry on: it stops robocopy, writes the details to RaGUI-crash.txt, says so and exits.
    /// The run stays marked as interrupted in RaGUI.json, so the next preview flags half-written files.
    /// </summary>
    private static void Crash(Exception? ex)
    {
        if (Interlocked.Exchange(ref _crashed, 1) != 0) return;

        // Closing the job ends every robocopy RaGUI started, before the message is shown.
        try { JobObject.Shared.Dispose(); } catch (Exception) { }

        string? log = null;
        try
        {
            log = Path.Combine(Path.GetDirectoryName(AppServices.Config.Path) ?? Path.GetTempPath(), "RaGUI-crash.txt");
            File.AppendAllText(log, $"{DateTime.Now:u}  RaGUI {typeof(App).Assembly.GetName().Version}\r\n{ex}\r\n\r\n");
        }
        catch (Exception) { log = null; }

        // Snapshot/dev mode: never pop up dialogs, just log and quit.
        if (!_silent)
        {
            var text = "RaGUI hit an unexpected error and has to close.\n\n" +
                       (ex?.Message ?? "Unknown error.") +
                       "\n\nIf a copy was running, it has been stopped. Files that were already copied are complete; " +
                       "start the same copy again to finish the rest." +
                       (log is null ? "" : "\n\nDetails were saved to:\n" + log);
            try { System.Windows.MessageBox.Show(text, "RaGUI", System.Windows.MessageBoxButton.OK, MessageBoxImage.Error); }
            catch (Exception) { }
        }
        Environment.Exit(1);
    }

    private static async Task SnapAsync(MainViewModel vm, string file, string page, string? source, string? target, string? op, string? wait, bool pause = false, bool e_arm = false)
    {
        await Task.Delay(400);
        var operation = Enum.TryParse<Operation>(op ?? "Copy", true, out var o) ? o : Operation.Copy;
        if (source is not null) vm.Simple.AddSources(source.Split('|'));
        if (target is not null) vm.Simple.Target = target;
        vm.Simple.Operation = operation;
        await Task.Delay(800);

        switch (page)
        {
            case "settings":
                vm.OpenSettingsCommand.Execute(null);
                await Task.Delay(1500);
                break;
            case "preview":
            case "run":
            {
                var jobs = JobPlanner.Plan(vm.Simple.Sources.Select(s => s.Path), vm.Simple.Target, operation, AppServices.Config.Settings.DefaultOptions);
                var pv = vm.ShowPreview(jobs, operation, AppServices.Config.Settings.AutoTune);
                if (e_arm) { while (pv.EarlyTarget is null && pv.IsLoading) await Task.Delay(50); pv.StartCommand.Execute(null); }
                if (page == "preview" && int.TryParse(wait, out var early)) { await Task.Delay(early); goto shoot; }
                while (pv.IsLoading) await Task.Delay(100);
                if (page == "run" && pv.Batch is not null)
                {
                    var run = vm.StartRun(pv.Batch, pv.RunBenchmark, jobs);
                    if (wait == "done") while (run.IsRunning) await Task.Delay(200);
                    else await Task.Delay(int.TryParse(wait, out var ms) ? ms : 2500);
                    if (pause && run.IsRunning) { run.PauseResumeCommand.Execute(null); await Task.Delay(500); }
                }
                else await Task.Delay(500);
                break;
            }
        }
        shoot:
        await Task.Delay(300);
        _window!.Dispatcher.Invoke(() => Render(_window, file), DispatcherPriority.ContextIdle);
        Current.Shutdown();
    }

    private static void Render(Window w, string file)
    {
        var root = (FrameworkElement)w.Content;
        var dpi = VisualTreeHelper.GetDpi(w);
        var rtb = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Mica isn't captured by RenderTargetBitmap: paint the theme background first.
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = Current.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.Black;
            dc.DrawRectangle(bg, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        }
        rtb.Render(dv);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(file);
        enc.Save(fs);
    }
}
