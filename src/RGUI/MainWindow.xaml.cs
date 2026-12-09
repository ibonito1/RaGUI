using System.ComponentModel;
using System.Windows;
using RGUI.ViewModels;
using Wpf.Ui.Controls;

namespace RGUI;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();
        if (!App.IsWindows11)
        {
            WindowBackdropType = WindowBackdropType.None;
            SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.IsSilent && DataContext is MainViewModel { IsRunning: true })
        {
            var r = System.Windows.MessageBox.Show(this,
                "A copy is still running. Closing RGUI stops it.\n\nStop the copy and close?",
                "RGUI", System.Windows.MessageBoxButton.YesNo, MessageBoxImage.Warning, System.Windows.MessageBoxResult.No);
            if (r != System.Windows.MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnClosing(e);
    }
}
