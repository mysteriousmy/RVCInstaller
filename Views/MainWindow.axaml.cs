using Avalonia.Controls;

namespace RVCInstaller.Views;

public partial class MainWindow : Window
{

    public MainWindow()
    {
        InitializeComponent();
        this.Closing += MainWindow_Closing;
    }

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (DataContext is ViewModels.MainWindowViewModel vm && vm.IsInstalling)
        {
            e.Cancel = true;
            var dialog = new Window
            {
                Width = 400,
                Height = 180,
                Title = "操作被阻止",
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false,
                Content = new StackPanel
                {
                    Margin = new Avalonia.Thickness(20),
                    Spacing = 20,
                    Children =
                    {
                        new TextBlock { Text = "正在安装/下载/解压，不能关闭窗口！", FontSize = 18, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                        new Button { Content = "确定", Width = 100, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center }
                    }
                }
            };
            if (dialog.Content is StackPanel sp && sp.Children[1] is Button btn)
            {
                btn.Click += (_, __) => dialog.Close();
            }
            await dialog.ShowDialog(this);
        }
    }

    // 处理选择目录按钮点击，传递Window给命令
    private async void OnSelectDirectoryClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is RVCInstaller.ViewModels.MainWindowViewModel vm)
        {
            // 兼容 Avalonia 11 事件参数，获取 Window
            var window = this;
            await vm.SelectDirectoryCommand.ExecuteAsync(window);
        }
    }
}