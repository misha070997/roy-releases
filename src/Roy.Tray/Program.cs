using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Roy.Core.Status;
using Roy.Core.Tailscale;
using static Roy.Tray.Native;

namespace Roy.Tray;

/// <summary>
/// Roy.exe — значок в трее. Окна своего нет: «Открыть Roy» показывает веб-страницу службы в Edge
/// (режим приложения, без адресной строки). Значок забирает у службы задачи, которые странице недоступны:
/// выбор папки, SSH, права администратора, открытие папок и сайтов.
/// </summary>
internal static class Program
{
    private const uint WM_TRAY = WM_APP + 1, WM_STATE = WM_APP + 2, WM_OPEN = WM_APP + 3;
    private const int CmdOpen = 1, CmdTools = 2, CmdExit = 3;

    private static IntPtr _hwnd;
    private static uint _taskbarCreated;
    private static TrayState _state = TrayState.Sync;
    private static string _tip = "Roy";
    private static AgentClient _agent = null!;
    private static readonly CancellationTokenSource Stop = new();

    [STAThread]
    private static int Main(string[] args)
    {
        if (ConfigApply.HandleArgs(args) is { } code) return code;

        // Один значок на пользователя: повторный запуск просто открывает окно
        using var mutex = new Mutex(true, @"Local\RoyTray", out var first);
        _agent = new AgentClient(AgentClient.LoadPort());
        if (!first)
        {
            OpenWindow();
            return 0;
        }

        Portable.StartAgent();
        CreateTrayWindow();
        AddIcon();

        _ = Task.Run(StatusLoop);
        _ = Task.Run(TaskLoop);
        _ = Task.Run(TailscaleLoop);
        if (!args.Contains("--background")) OpenWindow();

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        Stop.Cancel();
        RemoveIcon();
        Portable.StopAgent();
        return 0;
    }

    // ---------- окно программы (веб-страница службы) ----------

    public static void OpenWindow()
    {
        var url = _agent.Base;
        var edge = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        }.Select(p => Path.Combine(p, "Microsoft", "Edge", "Application", "msedge.exe")).FirstOrDefault(File.Exists);
        try
        {
            if (edge is not null)
            {
                var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roy", "window");
                var psi = new ProcessStartInfo(edge) { UseShellExecute = false };
                foreach (var a in new[] { $"--app={url}", $"--user-data-dir={profile}", "--window-size=1060,740", "--no-first-run",
                             "--no-default-browser-check", "--disable-features=Translate" })
                    psi.ArgumentList.Add(a);
                Process.Start(psi);
            }
            else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MessageBoxW(IntPtr.Zero, "Не удалось открыть окно Roy: " + ex.Message + "\nАдрес: " + url, "Roy", 0x10);
        }
    }

    // ---------- значок ----------

    private static unsafe void CreateTrayWindow()
    {
        var cls = "RoyTrayWindow";
        fixed (char* name = cls)
        {
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)sizeof(WNDCLASSEX), lpfnWndProc = &WndProc, hInstance = GetModuleHandleW(IntPtr.Zero), lpszClassName = name,
            };
            RegisterClassExW(ref wc);
        }
        _hwnd = CreateWindowExW(0, cls, "Roy", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(IntPtr.Zero), IntPtr.Zero);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    }

    private static unsafe NOTIFYICONDATA Data()
    {
        var d = new NOTIFYICONDATA
        {
            cbSize = (uint)sizeof(NOTIFYICONDATA), hWnd = _hwnd, uID = 1, uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAY, hIcon = Icons.Get(_state),
        };
        var tip = _tip.Length > 127 ? _tip[..127] : _tip;
        for (var i = 0; i < tip.Length; i++) d.szTip[i] = tip[i];
        return d;
    }

    private static void AddIcon() { var d = Data(); Shell_NotifyIconW(NIM_ADD, ref d); }
    private static void UpdateIcon() { var d = Data(); Shell_NotifyIconW(NIM_MODIFY, ref d); }
    private static void RemoveIcon() { var d = Data(); Shell_NotifyIconW(NIM_DELETE, ref d); }

    [UnmanagedCallersOnly]
    private static IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        try
        {
            if (m == WM_TRAY)
            {
                var ev = (uint)(l.ToInt64() & 0xFFFF);
                if (ev == WM_LBUTTONUP) OpenWindow();
                else if (ev == WM_RBUTTONUP) ShowMenu();
                return IntPtr.Zero;
            }
            if (m == WM_STATE) { UpdateIcon(); return IntPtr.Zero; }
            if (m == WM_OPEN) { OpenWindow(); return IntPtr.Zero; }
            if (m == _taskbarCreated && m != 0) { AddIcon(); return IntPtr.Zero; } // проводник перезапустился
            if (m == WM_DESTROY) { PostQuitMessage(0); return IntPtr.Zero; }
        }
        catch { }
        return DefWindowProcW(h, m, w, l);
    }

    private static void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING | MF_GRAYED, 100, _tip);
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING, CmdOpen, "Открыть Roy");
        if (!Portable.On) AppendMenuW(menu, MF_STRING, CmdTools, "Обслуживание…");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING, CmdExit, Portable.On ? "Выход (синхронизация остановится)" : "Выход");
        GetCursorPos(out var p);
        SetForegroundWindow(_hwnd);
        var cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, p.x, p.y, 0, _hwnd, IntPtr.Zero);
        PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        switch (cmd)
        {
            case CmdOpen: OpenWindow(); break;
            case CmdTools: Tasks.RunTools(); break;
            case CmdExit: PostQuitMessage(0); break;
        }
    }

    private static void SetState(TrayState s, string tip)
    {
        if (s == _state && tip == _tip) return;
        _state = s;
        _tip = tip;
        PostMessageW(_hwnd, WM_STATE, IntPtr.Zero, IntPtr.Zero);
    }

    // ---------- фоновые циклы ----------

    /// <summary>Раз в 5 с: состояние службы → цвет значка и подсказка.</summary>
    private static async Task StatusLoop()
    {
        while (!Stop.IsCancellationRequested)
        {
            try
            {
                var st = await _agent.StatusAsync();
                var sync = await _agent.SyncAsync();
                var peers = await _agent.PeersAsync();
                var online = peers.Count(p => p.Online);
                if (sync.Any(f => !f.Exists || !string.IsNullOrEmpty(f.Warning)))
                    SetState(TrayState.Error, "Roy — есть проблемы с папками");
                else if (sync.Count > 0 && online == 0)
                    SetState(TrayState.Offline, "Roy — нет связи с другими устройствами");
                else if (sync.Any(f => f.Busy is { Count: > 0 }))
                    SetState(TrayState.Sync, "Roy — синхронизация…");
                else
                    SetState(TrayState.Ok, sync.Count == 0 ? "Roy — папок пока нет" : $"Roy — актуально · устройств на связи: {online}");
            }
            catch
            {
                SetState(TrayState.Error, Portable.On ? "Roy — агент запускается…" : "Roy — служба не отвечает");
            }
            try { await Task.Delay(5000, Stop.Token); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Задачи от веб-окна.</summary>
    private static async Task TaskLoop()
    {
        while (!Stop.IsCancellationRequested)
        {
            TrayTask? t;
            try { t = await _agent.NextTaskAsync(Stop.Token); }
            catch (OperationCanceledException) { return; }
            catch { try { await Task.Delay(3000, Stop.Token); } catch (OperationCanceledException) { return; } continue; }
            if (t is null) continue;
            _ = Task.Run(async () =>
            {
                string result;
                bool ok;
                try { result = await Tasks.RunAsync(t, _agent); ok = true; }
                catch (Exception ex) { result = ex.Message; ok = false; }
                await _agent.CompleteAsync(t.Id, ok, result);
            });
        }
    }

    /// <summary>Список устройств Tailscale для службы (она работает под своей учёткой и сама его не видит).</summary>
    private static async Task TailscaleLoop()
    {
        while (!Stop.IsCancellationRequested)
        {
            try
            {
                if (TailscaleProbe.FindExe() is { } exe)
                {
                    var (code, json) = await TailscaleProbe.RunAsync(exe, "status --json", Stop.Token);
                    if (code == 0) await _agent.PushTailscaleAsync(json);
                }
            }
            catch { }
            try { await Task.Delay(30_000, Stop.Token); } catch (OperationCanceledException) { }
        }
    }
}
