using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RaGUI.ViewModels;

namespace RaGUI.Views;

public partial class SimpleView : UserControl
{
    public SimpleView()
    {
        InitializeComponent();
    }

    private SimpleViewModel? Vm => DataContext as SimpleViewModel;

    private void Zone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    // Anywhere in the view adds to "From"; the To card handles its own drops.
    private void From_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) Vm?.AddSources(paths);
    }

    private void To_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) Vm?.SetTargetFromDrop(paths);
        e.Handled = true;
    }

    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var menu = new ContextMenu { PlacementTarget = RecentButton, Placement = PlacementMode.Bottom };
        foreach (var pair in vm.Recent)
        {
            var item = new MenuItem { Header = $"{pair.Source}  →  {pair.Target}" };
            var p = pair;
            item.Click += (_, _) => vm.UseRecentCommand.Execute(p);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
