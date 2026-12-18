using System.Windows;
using NetworkBeast.App.Services;
using NetworkBeast.App.ViewModels;

namespace NetworkBeast.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this);
        StateChanged += (_, _) => { if (DataContext is MainViewModel vm) vm.IsMinimized = WindowState == WindowState.Minimized; };
        IsVisibleChanged += (_, _) => { if (DataContext is MainViewModel vm) vm.IsMinimized = !IsVisible || WindowState == WindowState.Minimized; };
        SizeChanged += (_, _) => { if (DataContext is MainViewModel vm) vm.CompactRail = ActualWidth < 1080; };
        Closing += (_, _) => (Application.Current as App)?.ExitApp();
    }
}
