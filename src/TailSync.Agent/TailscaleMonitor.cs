using TailSync.Core.Tailscale;

namespace TailSync.Agent;

/// <summary>Раз в 30 секунд проверяет Tailscale и хранит последний результат.</summary>
public sealed class TailscaleMonitor(ILogger<TailscaleMonitor> log) : BackgroundService
{
    public TailscaleInfo Current { get; private set; } = new(false, false, null, null);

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
