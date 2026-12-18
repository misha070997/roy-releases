using System.Diagnostics;
using Roy.Core.Config;

namespace Roy.Tray;

/// <summary>
/// Переносная версия (рядом лежит portable.txt): службы нет, окно само запускает агент
/// из папки agent\ без окна и перезапускает его, если тот завершился (обновление, смена сети, сбой).
/// Агент работает, пока открыт Roy в трее.
/// </summary>
public static class Portable
{
    public static readonly string? Root = ConfigLoader.PortableRoot();
    public static bool On => Root is not null;

    private static Process? _agent;
    private static bool _stopping;
    private static readonly object Gate = new();

    private static string AgentExe => Path.Combine(Root!, "agent", "Roy.Agent.exe");
    private static string ConfigPath => Path.Combine(Root!, "data", "config.json");

    public static void StartAgent()
    {
        if (!On) return;
        lock (Gate)
        {
            _stopping = false;
            if (_agent is { HasExited: false }) return;
            if (!File.Exists(AgentExe)) return;
            var psi = new ProcessStartInfo(AgentExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(AgentExe)!,
            };
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(ConfigPath);
            try
            {
                var p = Process.Start(psi);
                if (p is null) return;
                p.EnableRaisingEvents = true;
                p.Exited += (_, _) =>
                {
                    if (_stopping) return;
                    _ = Task.Delay(2000).ContinueWith(_ => StartAgent());
                };
                _agent = p;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    public static void StopAgent()
    {
        lock (Gate)
        {
            _stopping = true;
            try
            {
                if (_agent is { HasExited: false })
                {
                    _agent.Kill(true);
                    _agent.WaitForExit(10_000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _agent = null;
        }
    }

    public static void RestartAgent()
    {
        StopAgent();
        StartAgent();
    }
}
