using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RaGUI.ViewModels;

namespace RaGUI.Views;

public partial class AdvancedView : UserControl
{
    public AdvancedView()
    {
        InitializeComponent();
    }

    private AdvancedViewModel? Vm => DataContext as AdvancedViewModel;

    private static PaneViewModel? PaneOf(object sender) => (sender as FrameworkElement)?.DataContext as PaneViewModel;

    private void Pane_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListView lv && PaneOf(sender) is { } pane)
        {
            Vm?.Activate(pane);
            pane.SetSelection(lv.SelectedItems.Cast<EntryItem>());
        }
    }

    private void Pane_GotFocus(object sender, RoutedEventArgs e)
    {
        if (PaneOf(sender) is { } pane) Vm?.Activate(pane);
    }

    private void Pane_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListView lv && lv.SelectedItem is EntryItem item && PaneOf(sender) is { } pane) pane.Open(item);
    }

    private void Pane_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ListView lv || PaneOf(sender) is not { } pane) return;
        if (e.Key == Key.Enter && lv.SelectedItem is EntryItem item) { pane.Open(item); e.Handled = true; }
        else if (e.Key == Key.Back) { pane.UpCommand.Execute(null); e.Handled = true; }
    }

    private void Pane_Drop(object sender, DragEventArgs e)
    {
        if (PaneOf(sender) is not { } pane || e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        var p = paths[0];
        pane.Navigate(Directory.Exists(p) ? p : Path.GetDirectoryName(p) ?? p);
    }
}
