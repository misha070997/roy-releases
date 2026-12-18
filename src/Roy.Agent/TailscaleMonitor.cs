using Roy.Core.Tailscale;

namespace Roy.Agent;

/// <summary>Раз в 30 секунд проверяет Tailscale и хранит последний результат.</summary>
public sealed class TailscaleMonitor(ILogger<TailscaleMonitor> log) : BackgroundService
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

            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }
}
