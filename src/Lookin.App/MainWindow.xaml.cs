using Lookin.App.ViewModels;
using Wpf.Ui.Controls;

namespace Lookin.App;

public partial class MainWindow : FluentWindow
{
    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        InitializeComponent();
        ViewModel = new MainViewModel();
        DataContext = ViewModel;
    }
}
