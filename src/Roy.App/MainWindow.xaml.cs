using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Status;

namespace Roy.App;

public sealed partial class MainWindow : Window
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    // Окно читает порт из того же config.json, что и служба (создаёт его служба, не окно)
    private readonly NodeConfig _config = LoadConfig();

    private static NodeConfig LoadConfig()
    {
        var path = ConfigLoader.ResolveConfigPath([]);
        try { return File.Exists(path) ? ConfigLoader.LoadOrCreate(path) : new NodeConfig(); }
        catch { return new NodeConfig(); }
    }

    private const string TailscaleAbout =
        "Tailscale — частная сеть между вашими устройствами поверх интернета. " +
        "Устройства видят друг друга по постоянным адресам, трафик шифруется, " +
        "порты на роутере открывать не нужно. Бесплатно для личного использования.";

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(440, 560));
        ExtendsContentIntoTitleBar = false;
    }

    /// <summary>Ждёт, пока содержимое окна загрузится (нужно для диалогов).</summary>
    public Task<XamlRoot> WaitLoadedAsync()
    {
        if (Root.IsLoaded) return Task.FromResult(Root.XamlRoot);
        var tcs = new TaskCompletionSource<XamlRoot>();
        Root.Loaded += (_, _) => tcs.TrySetResult(Root.XamlRoot);
        return tcs.Task;
    }

    public async Task RefreshAsync()
    {
        try
        {
            var url = $"http://127.0.0.1:{_config.Port}/api/status";
            var s = await Http.GetFromJsonAsync(url, RoyJsonContext.Default.AgentStatus);
            if (s is null) throw new InvalidOperationException("пустой ответ");
            Show(s);
        }
        catch (Exception ex)
        {
            NodeName.Text = "Roy";
            NodeInfo.Text = $"Служба агента не отвечает ({ex.Message})";
        }
    }

    private void Show(AgentStatus s)
    {
        NodeName.Text = s.NodeName;
        NodeInfo.Text = $"{(s.NodeRole == NodeRoles.Archive ? "Архивный узел" : "Рабочий узел")} · v{s.Version}";

        TailscaleState.Text = !s.Tailscale.Installed ? "не установлен"
            : s.Tailscale.Running ? $"подключён ({s.Tailscale.Version})" : "установлен, не подключён";

        TransportState.Text = s.TransportMode switch
        {
            TransportModes.Taildrop => "Taildrop",
            TransportModes.Mixed => "Taildrop + агент (запасной)",
            _ => "Агент",
        };
        AccountState.Text = s.AccountMode == AccountModes.Mapping ? "Сопоставление" : "Скрытая служебная учётка";

        if (!s.Tailscale.Installed)
        {
            TailscaleBar.Severity = InfoBarSeverity.Warning;
            TailscaleBar.Title = "Tailscale не установлен";
            TailscaleBar.Message = TailscaleAbout + " Без него синхронизация идёт только по локальной сети.";
            InstallTailscale.Visibility = Visibility.Visible;
            TailscaleBar.IsOpen = true;
        }
        else if (!s.Tailscale.Running)
        {
            TailscaleBar.Severity = InfoBarSeverity.Informational;
            TailscaleBar.Title = "Tailscale не подключён";
            TailscaleBar.Message = "Откройте Tailscale и войдите в аккаунт.";
            InstallTailscale.Visibility = Visibility.Collapsed;
            TailscaleBar.IsOpen = true;
        }
        else
        {
            TailscaleBar.IsOpen = false;
        }

        Folders.Items.Clear();
        foreach (var f in s.Folders)
        {
            Folders.Items.Add(new TextBlock
            {
                Text = $"{(f.Exists ? "●" : "○")}  {f.Id} — {f.ResolvedPath}",
                Opacity = f.Exists ? 1 : 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        NoFolders.Visibility = s.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void InstallTailscale_Click(object sender, RoutedEventArgs e)
    {
        // Установка через winget в отдельном окне — пользователь видит процесс
        // и САМ принимает лицензию Tailscale (флаг --accept-package-agreements не передаём).
        // Вход в аккаунт Tailscale пользователь делает сам.
        try
        {
            Process.Start(new ProcessStartInfo("winget", "install --id Tailscale.Tailscale -e")
            { UseShellExecute = true });
        }
        catch
        {
            Process.Start(new ProcessStartInfo("https://tailscale.com/download/windows") { UseShellExecute = true });
        }
    }
}
