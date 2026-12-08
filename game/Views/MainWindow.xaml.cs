using System.ComponentModel;
using System.Windows;
using Guandan.ViewModels;

namespace Guandan.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _model;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_model.HasUnfinishedMatch && MessageBox.Show(this, "退出后将丢失本场进度。确定退出？", "退出掼蛋",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
        if (!e.Cancel) _model.Stop();
        base.OnClosing(e);
    }
}
