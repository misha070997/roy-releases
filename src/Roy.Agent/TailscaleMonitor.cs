using Roy.Core.Tailscale;

namespace Roy.Agent;

/// <summary>Раз в 30 секунд проверяет Tailscale и хранит последний результат.</summary>
public sealed class TailscaleMonitor(Restarter restarter, ILogger<TailscaleMonitor> log) : BackgroundService
{
    public TailscaleInfo Current { get; private set; } = new(false, false, null, null);

    // Список устройств от окна Roy: служба (учётка roy-svc) не может спросить Tailscale сама,
    // а окно работает под пользователем, который вошёл в Tailscale.
    private List<TailscalePeer> _pushed = [];
    private DateTimeOffset _pushedAt;

    public void Push(List<TailscalePeer> peers) { _pushed = peers; _pushedAt = DateTimeOffset.Now; }

    public List<TailscalePeer> Pushed => DateTimeOffset.Now - _pushedAt < TimeSpan.FromMinutes(3) ? _pushed : [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        bool? lastRunning = null;
        var socketSeen = false;
        while (!ct.IsCancellationRequested)
        {
            Current = await TailscaleProbe.ProbeAsync(ct);

            if (lastRunning != Current.Running)
            {
                if (!Current.Installed)
                    log.LogWarning("Tailscale не установлен — работает только локальная сеть");
                else
                    log.LogInformation("Tailscale {Version}: {State}", Current.Version,
                        Current.Running ? "подключён" : "не подключён");
                lastRunning = Current.Running;
            }

            // Контейнер: после перезапуска tailscaled подключённая папка с сокетом устаревает (systemd создаёт её заново).
            // Перезапуск контейнера подключает новую. Без удачного ответа раньше не перезапускаемся — чтобы не зациклиться.
            if (Current.ExePath == TailscaleProbe.SocketPath) socketSeen = true;
            else if (socketSeen && !File.Exists(TailscaleProbe.SocketPath) && TailscaleProbe.HasTailscaleAddress())
            {
                restarter.Request("Tailscale на сервере перезапущен", TimeSpan.FromSeconds(1));
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }
}
