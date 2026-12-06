using System.Diagnostics;

namespace TailSync.Core.Tailscale;

public sealed record TailscaleInfo(bool Installed, bool Running, string? Version, string? ExePath);

/// <summary>Проверка, установлен ли Tailscale и отвечает ли он.</summary>
public static class TailscaleProbe
{
    public static string? FindExe()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
              ]
            : ["/usr/bin/tailscale", "/usr/local/bin/tailscale", "/usr/sbin/tailscale"];

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // В PATH
        var name = OperatingSystem.IsWindows() ? "tailscale.exe" : "tailscale";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var p = Path.Combine(dir.Trim(), name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static async Task<TailscaleInfo> ProbeAsync(CancellationToken ct = default)
    {
        var exe = FindExe();
        if (exe is null) return new TailscaleInfo(false, false, null, null);

        var (code, output) = await RunAsync(exe, "version", ct);
        var version = code == 0 ? output.Split('\n').FirstOrDefault()?.Trim() : null;

        var (statusCode, _) = await RunAsync(exe, "status", ct);
        return new TailscaleInfo(true, statusCode == 0, version, exe);
    }

    public static async Task<(int Code, string Output)> RunAsync(string exe, string args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return (p.ExitCode, output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (-1, ex.Message);
        }
    }
}
