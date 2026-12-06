using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TailSync.App;

/// <summary>Приложение живёт в трее; окно открывается по клику на иконку.</summary>
public partial class App : Application
{
    private MainWindow? _window;
    private TaskbarIcon? _tray;
    private bool _exiting;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.AppWindow.Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;          // крестик прячет окно, а не закрывает приложение
            _window.AppWindow.Hide();
        };

        var menu = new MenuFlyout();
        var open = new MenuFlyoutItem { Text = "Открыть" };
        open.Click += (_, _) => ShowWindow();
        var exit = new MenuFlyoutItem { Text = "Выход" };
        exit.Click += (_, _) => ExitApp();
        menu.Items.Add(open);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(exit);

        _tray = new TaskbarIcon
        {
            ToolTipText = "TailSync",
            IconSource = new GeneratedIconSource
            {
                Text = "TS",
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 90, 160)),
            },
            ContextFlyout = menu,
            LeftClickCommand = new RelayCommand(ShowWindow),
        };
        _tray.ForceCreate();

        // Первый запуск — показываем окно, дальше приложение в трее
        ShowWindow();
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.AppWindow.Show();
        _window.Activate();
        _ = _window.RefreshAsync();
    }

    private void ExitApp()
    {
        _exiting = true;
        _tray?.Dispose();
        _window?.Close();
        Exit();
    }
}
