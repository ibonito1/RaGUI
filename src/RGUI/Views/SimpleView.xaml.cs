using System.Windows;
using System.Windows.Controls;
using RGUI.Core.Config;
using RGUI.ViewModels;

namespace RGUI.Views;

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

    private void From_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) Vm?.AddSources(paths);
    }

    private void To_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) Vm?.SetTargetFromDrop(paths);
    }

    private void Recent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RecentBox.SelectedItem is RecentPair p)
        {
            Vm?.UseRecentCommand.Execute(p);
            RecentBox.SelectedItem = null;
        }
    }
}
