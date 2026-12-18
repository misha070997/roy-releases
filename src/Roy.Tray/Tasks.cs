using System.Diagnostics;
using Roy.Core.Status;
using static Roy.Tray.Native;

namespace Roy.Tray;

/// <summary>Выполнение задач веб-окна (см. TrayTaskKinds). Возвращает текст результата; ошибка — исключение.</summary>
internal static class Tasks
{
    public static async Task<string> RunAsync(TrayTask t, AgentClient agent)
    {
        switch (t.Kind)
        {
            case TrayTaskKinds.PickFolder:
            {
                var path = await OnSta(() => PickFolder());
                if (path is null) return "";
                await ConfigApply.EnsureAccessAsync(path);
                return path;
            }
            case TrayTaskKinds.OpenPath:
            {
                if (Directory.Exists(t.Arg)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{t.Arg}\"") { UseShellExecute = false });
                else if (File.Exists(t.Arg)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{t.Arg}\"") { UseShellExecute = false });
                else throw new FileNotFoundException("Не найдено: " + t.Arg);
                return "";
            }
            case TrayTaskKinds.OpenUrl:
            {
                if (!Uri.TryCreate(t.Arg, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("только https-ссылки");
                Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
                return "";
            }
            case TrayTaskKinds.Ssh:
            {
                if (Portable.On) throw new InvalidOperationException("В переносной версии SSH не включается — установите Roy.");
                var err = await ConfigApply.SshAsync(t.Arg.Length > 0);
                if (err is not null) throw new InvalidOperationException(err);
                await agent.RestartAgentAsync();
                return "";
            }
            case TrayTaskKinds.SshConnect:
            {
                var (user, host) = UserHost(t.Arg);
                return await SshSetup.ConnectAsync(agent, user, host) is { } e ? throw new InvalidOperationException(e) : "";
            }
            case TrayTaskKinds.TailRemoteRemote:
            {
                var (user, host) = UserHost(t.Arg);
                return await SshSetup.InstallTailRemoteRemoteAsync(agent, user, host) is { } e ? throw new InvalidOperationException(e) : "";
            }
            case TrayTaskKinds.TailRemoteHere:
                await SshSetup.InstallTailRemoteHereAsync();
                return "";
            case TrayTaskKinds.Tools:
                RunTools();
                return "";
            case TrayTaskKinds.SigningKey:
                return UpdateSigning.CreateOrGetPublicKey();
            case TrayTaskKinds.PublishUpdate:
            {
                var zip = await OnSta(() => PickZip());
                if (zip is null) throw new OperationCanceledException("Архив не выбран.");
                var pkg = UpdateSigning.Prepare(zip);
                var targets = t.Arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var results = await agent.PublishUpdateAsync(pkg, targets);
                return results.Count == 0 ? "Нет ответа от службы."
                    : $"Версия {pkg.Version}:\n" + string.Join("\n", results.Select(r => $"{(r.Ok ? "✓" : "✗")} {r.Node}: {r.Message}"));
            }
            default:
                throw new NotSupportedException("неизвестная задача " + t.Kind);
        }
    }

    private static (string User, string Host) UserHost(string arg)
    {
        var i = arg.LastIndexOf('@');
        if (i <= 0 || i == arg.Length - 1) throw new ArgumentException("нужно user@host");
        var user = arg[..i];
        var host = arg[(i + 1)..];
        // Без пробелов и кавычек: строка уходит в командную строку ssh
        if (user.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^') ||
            host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '_')))
            throw new ArgumentException("недопустимые символы в адресе");
        return (user, host);
    }

    public static void RunTools()
    {
        var ps1 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "agent", "roy-tools.ps1"));
        if (!File.Exists(ps1)) throw new FileNotFoundException("Не найден " + ps1);
        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ps1}\"")
            { UseShellExecute = false, CreateNoWindow = true });
    }

    // ---------- окна выбора (нужен поток STA) ----------

    private static Task<T> OnSta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>();
        var th = new Thread(() =>
        {
            CoInitializeEx(IntPtr.Zero, 2); // COINIT_APARTMENTTHREADED
            try { tcs.SetResult(f()); } catch (Exception ex) { tcs.SetException(ex); }
        });
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return tcs.Task;
    }

    private static unsafe string? PickFolder()
    {
        const uint BIF_RETURNONLYFSDIRS = 0x1, BIF_NEWDIALOGSTYLE = 0x40, BIF_EDITBOX = 0x10;
        var buf = stackalloc char[1024];
        fixed (char* title = "Папка для синхронизации")
        {
            var bi = new BROWSEINFO
            {
                hwndOwner = GetForegroundWindow(), pszDisplayName = buf, lpszTitle = title,
                ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE | BIF_EDITBOX,
            };
            var pidl = SHBrowseForFolderW(ref bi);
            if (pidl == IntPtr.Zero) return null;
            try
            {
                var path = stackalloc char[1024];
                return SHGetPathFromIDListW(pidl, path) ? new string(path) : null;
            }
            finally { CoTaskMemFree(pidl); }
        }
    }

    private static unsafe string? PickZip()
    {
        var file = stackalloc char[1024];
        file[0] = '\0';
        fixed (char* filter = "Архив сборки Roy (roy-windows.zip)\0*.zip\0\0")
        fixed (char* title = "Выберите roy-windows.zip")
        {
            var ofn = new OPENFILENAME
            {
                lStructSize = sizeof(OPENFILENAME), hwndOwner = GetForegroundWindow(), lpstrFilter = filter, lpstrFile = file, nMaxFile = 1024,
                lpstrTitle = title, Flags = 0x00001000 | 0x00000800 | 0x00080000, // FILEMUSTEXIST | PATHMUSTEXIST | EXPLORER
            };
            return GetOpenFileNameW(ref ofn) ? new string(file) : null;
        }
    }
}
