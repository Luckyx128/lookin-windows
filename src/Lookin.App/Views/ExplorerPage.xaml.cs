using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lookin.App.ViewModels;

namespace Lookin.App.Views;

public partial class ExplorerPage : System.Windows.Controls.UserControl
{
    public ExplorerPage()
    {
        InitializeComponent();
    }

    private ExplorerViewModel? ViewModel => DataContext as ExplorerViewModel;

    private void OnTreemapNodeSelected(object? sender, int nodeIndex)
    {
        ViewModel?.SelectNode(nodeIndex);
    }

    private void OnTreemapNodeDrillDown(object? sender, int nodeIndex)
    {
        ViewModel?.NavigateToDirectory(nodeIndex);
    }

    private void OnTreemapOpenInExplorer(object? sender, int nodeIndex)
    {
        ViewModel?.OpenInExplorer(null);
    }

    private void OnTreemapCopyPath(object? sender, int nodeIndex)
    {
        ViewModel?.CopyPath(null);
    }

    private void OnTreemapMoveToRecycleBin(object? sender, int nodeIndex)
    {
        ViewModel?.RequestDelete(nodeIndex);
    }

    private void OnBreadcrumbItemClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BreadcrumbItem item })
        {
            ViewModel?.BreadcrumbClicked(item);
        }
    }

    private void OnDataGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel?.SelectedItem != null)
        {
            if (ViewModel.SelectedItem.IsDirectory)
            {
                ViewModel.NavigateToDirectory(ViewModel.SelectedItem.NodeIndex);
            }
        }
    }
}
