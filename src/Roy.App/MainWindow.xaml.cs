using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Status;
using Roy.Core.Sync;
using FileVersionInfo = Roy.Core.Sync.FileVersionInfo;

namespace Roy.App;

/// <summary>
/// Этап 6: компактное окно — Устройства · Папки · История и конфликты · Управление.
/// Всё читается у агента (127.0.0.1), настройки сохраняются через запрос прав администратора.
/// </summary>
public sealed partial class MainWindow : Window
{
    // Порт берём из config.json, если окно может его прочитать (обычно он доступен только администраторам —
    // тогда стандартный 47800).
    private readonly AgentClient _agent = new(LoadPort());

    private AgentStatus? _status;
    private NodeConfig? _cfg;          // редактируемая копия настроек (без ключа сети)
    private bool _dirty;
    private string _tab = "devices";
    private int _render;               // защита от устаревших ответов при быстром переключении вкладок

    private static int LoadPort()
    {
        try
        {
            var path = ConfigLoader.ResolveConfigPath([]);
            return File.Exists(path) ? ConfigLoader.LoadOrCreate(path).Port : new NodeConfig().Port;
        }
        catch { return new NodeConfig().Port; }
    }

    private const string TailscaleAbout =
        "Tailscale — частная сеть между вашими устройствами поверх интернета. " +
        "Устройства видят друг друга по постоянным адресам, трафик шифруется, " +
        "порты на роутере открывать не нужно. Бесплатно для личного использования.";

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(560, 680));
        ExtendsContentIntoTitleBar = false;
        _ = PushTailscaleLoopAsync();
    }

    /// <summary>Раз в 30 с передаёт агенту список устройств Tailscale (служба под своей учёткой его не видит).</summary>
    private async Task PushTailscaleLoopAsync()
    {
        while (true)
        {
            try
            {
                if (Roy.Core.Tailscale.TailscaleProbe.FindExe() is { } exe)
                {
                    var (code, json) = await Roy.Core.Tailscale.TailscaleProbe.RunAsync(exe, "status --json", CancellationToken.None);
                    if (code == 0) await _agent.PushTailscaleAsync(json);
                }
            }
            catch { }
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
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
            _status = await _agent.StatusAsync() ?? throw new InvalidOperationException("пустой ответ");
            ShowHeader(_status);
            if (!_dirty) _cfg = await _agent.ConfigAsync();
        }
        catch (Exception ex)
        {
            _status = null;
            NodeName.Text = "Roy";
            NodeInfo.Text = $"Служба агента не отвечает ({ex.Message})";
        }
        await RenderAsync();
    }

    private void ShowHeader(AgentStatus s)
    {
        NodeName.Text = s.NodeName;
        var ts = !s.Tailscale.Installed ? "Tailscale не установлен"
            : s.Tailscale.Running ? "Tailscale подключён" : "Tailscale не подключён";
        NodeInfo.Text = $"{(s.NodeRole == NodeRoles.Archive ? "Архивный узел" : "Рабочий узел")} · v{s.Version} · {ts}";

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
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            _tab = tag;
            await RenderAsync();
        }
    }

    private async Task RenderAsync()
    {
        var token = ++_render;
        Page.Children.Clear();
        if (_status is null)
        {
            Page.Children.Add(Note(Portable.On ? "Агент Roy запускается… Подождите несколько секунд и нажмите «Обновить». Если не помогло — проверьте, что в папке есть agent\\Roy.Agent.exe и что установленная служба Roy не занимает тот же порт." : "Нет связи со службой Roy на этом компьютере. Проверьте, что служба запущена, и нажмите «Обновить»."));
            return;
        }
        try
        {
            switch (_tab)
            {
                case "devices": await RenderDevicesAsync(token); break;
                case "folders": await RenderFoldersAsync(token); break;
                case "history": await RenderHistoryAsync(token); break;
                default: RenderManage(); break;
            }
        }
        catch (Exception ex)
        {
            if (token == _render) Page.Children.Add(Note($"Не удалось получить данные: {ex.Message}"));
        }
    }

    // ---------- Устройства ----------

    private async Task RenderDevicesAsync(int token)
    {
        var peers = await _agent.PeersAsync() ?? [];
        if (token != _render) return;

        // Первый запуск: папок нет и никого не видно — предлагаем два простых пути
        if (_cfg is { Folders.Count: 0 } && peers.Count == 0)
        {
            var first = new Button { Content = "Выбрать папку", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            first.Click += async (_, _) => await AddFirstFolderAsync();
            var join = new Button { Content = "Ввести код" };
            join.Click += async (_, _) => await EnterCodeAsync();
            Page.Children.Add(Card(new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    Text("С чего начать"),
                    Note("Это первое устройство? Выберите папку, которую нужно держать одинаковой на всех компьютерах."),
                    first,
                    Note("Roy уже стоит на другом компьютере? Там нажмите «Пригласить устройство» и введите код здесь."),
                    join,
                },
            }));
        }

        Page.Children.Add(Header("Устройства"));
        Page.Children.Add(Row("●", $"{_status!.NodeName} (этот компьютер)", "на связи"));
        foreach (var p in peers.OrderByDescending(p => p.Online).ThenBy(p => p.Node, StringComparer.OrdinalIgnoreCase))
        {
            string detail;
            if (!p.Online)
                detail = p.LastSeen is { } seen ? $"не на связи, был {Time(seen)}" : "не на связи";
            else if (p.RelayVia is { } via)
                detail = $"через {via}" + (p.LatencyMs is { } ms ? $" · {ms} мс" : "");
            else
                detail = (p.Via is null ? "напрямую" : $"напрямую ({p.Via})") + (p.LatencyMs is { } ms2 ? $" · {ms2} мс" : "");
            if (p.Version is { } ver) detail += $" · v{ver}";
            Button? sshBtn = null;
            if (p.Online && p.SshUser is { } sshUser)
            {
                sshBtn = new Button { Content = "SSH" };
                ToolTipService.SetToolTip(sshBtn, $"Открыть терминал на {p.Node} (вход под «{sshUser}»)");
                var peer = p;
                sshBtn.Click += async (_, _) => await ConnectSshAsync(peer, sshUser);
            }
            Page.Children.Add(Row(p.Online ? "●" : "○", p.Node, detail, p.Online ? 1 : 0.6, sshBtn));
        }

        var sshTargets = peers.Where(p => p.Online && p.SshUser is not null).ToList();
        if (sshTargets.Count > 0)
        {
            var pick = new ComboBox
            {
                Header = "Подключиться по SSH", MinWidth = 240, PlaceholderText = "выберите устройство",
                ItemsSource = sshTargets.Select(p => p.Node).ToList(),
            };
            var go = new Button { Content = "Подключиться", VerticalAlignment = VerticalAlignment.Bottom };
            go.Click += async (_, _) =>
            {
                if (pick.SelectedIndex >= 0) await ConnectSshAsync(sshTargets[pick.SelectedIndex], sshTargets[pick.SelectedIndex].SshUser!);
            };
            var tr = new Button { Content = "Установить TailRemote", VerticalAlignment = VerticalAlignment.Bottom };
            ToolTipService.SetToolTip(tr, "По SSH скачать TailRemote на выбранный ПК и открыть его установщик на экране того ПК");
            tr.Click += async (_, _) =>
            {
                if (pick.SelectedIndex < 0) return;
                var p = sshTargets[pick.SelectedIndex];
                var ts = p.Routes.FirstOrDefault(r => r.Via == "tailscale")?.Address;
                var host = ts is null ? p.Node.ToLowerInvariant() : ts[..ts.LastIndexOf(':')];
                string? error;
                try { error = await SshSetup.InstallTailRemoteRemoteAsync(_agent, p.SshUser!, host); }
                catch (Exception ex) { error = ex.Message; }
                if (error is not null) await MessageAsync("TailRemote", error);
            };
            Page.Children.Add(Buttons(pick, go, tr));
        }
        if (peers.Count == 0)
            Page.Children.Add(Note("Других устройств пока не видно. Чтобы добавить компьютер: поставьте на него Roy, " +
                                   "здесь нажмите «Пригласить устройство», а там введите код."));

        var invite = new Button { Content = "Пригласить устройство" };
        invite.Click += async (_, _) => await InviteAsync();
        var enter = new Button { Content = "Ввести код" };
        enter.Click += async (_, _) => await EnterCodeAsync();
        Page.Children.Add(new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0), Children = { Buttons(invite, enter) } });
    }

    private async Task ConnectSshAsync(PeerNodeStatus p, string user)
    {
        // Сервер SSH пускает только из Tailscale: берём адрес Tailscale, иначе имя устройства (MagicDNS)
        var ts = p.Routes.FirstOrDefault(r => r.Via == "tailscale")?.Address;
        var host = ts is null ? p.Node.ToLowerInvariant() : ts[..ts.LastIndexOf(':')];
        string? error;
        try { error = await SshSetup.ConnectAsync(_agent, user, host); }
        catch (Exception ex) { error = ex.Message; }
        if (error is not null) await MessageAsync("SSH", error);
    }

    // ---------- Подключение по коду ----------

    private async Task InviteAsync()
    {
        PairResult r;
        try { r = await _agent.PairStartAsync(); }
        catch (Exception ex) { await MessageAsync("Не получилось", ex.Message); return; }
        if (!r.Ok || r.Code is null) { await MessageAsync("Не получилось", r.Message); return; }

        var code = new TextBlock
        {
            Text = r.Code, FontSize = 36, FontFamily = new FontFamily("Consolas"),
            IsTextSelectionEnabled = true, HorizontalAlignment = HorizontalAlignment.Center,
        };
        var d = new ContentDialog
        {
            Title = "Код для нового устройства",
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    code,
                    Note("На новом компьютере установите Roy, откройте его и нажмите «Ввести код». " +
                         $"Код одноразовый и действует до {r.Expires?.ToLocalTime():HH:mm}. " +
                         "Оба компьютера должны быть в Tailscale или в одной локальной сети."),
                    Note("Не отправляйте код посторонним: с ним устройство получит доступ к вашим папкам."),
                },
            },
            PrimaryButtonText = "Готово", CloseButtonText = "Отменить код",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Root.XamlRoot,
        };
        if (await d.ShowAsync() != ContentDialogResult.Primary) await _agent.PairCancelAsync();
        await RefreshAsync();
    }

    private async Task EnterCodeAsync()
    {
        var box = new TextBox { PlaceholderText = "K7M2-Q9XP", FontSize = 24, CharacterCasing = CharacterCasing.Upper, MaxLength = 12 };
        var d = new ContentDialog
        {
            Title = "Подключиться к другому устройству",
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    Note("На компьютере, где Roy уже работает, нажмите «Пригласить устройство» и введите показанный код."),
                    box,
                    Note("Этот компьютер перейдёт в сеть того устройства. Папки, которые здесь уже синхронизировались, " +
                         "останутся на диске, но в старой сети он больше участвовать не будет."),
                },
            },
            PrimaryButtonText = "Подключиться", CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Root.XamlRoot,
        };
        if (await d.ShowAsync() != ContentDialogResult.Primary) return;

        NodeInfo.Text = "Ищу устройство с этим кодом… (до минуты)";
        PairResult r;
        try { r = await _agent.PairJoinAsync(box.Text); }
        catch (Exception ex) { r = new PairResult(false, ex.Message); }
        await MessageAsync(r.Ok ? "Подключено" : "Не подключено", r.Message);
        if (r.Ok)
        {
            await Task.Delay(TimeSpan.FromSeconds(8)); // служба перезапускается
            _tab = "folders";
            Nav.SelectedItem = Nav.MenuItems[1];
        }
        await RefreshAsync();
    }

    private async Task AddFirstFolderAsync()
    {
        _cfg ??= await _agent.ConfigAsync();
        if (_cfg is null)
        {
            await MessageAsync("Нет связи", "Служба Roy не отдала настройки. Подождите несколько секунд и попробуйте ещё раз.");
            return;
        }
        if (await PickFolderAsync() is not { } picked) return;
        var id = new string(Path.GetFileName(picked.TrimEnd('\\'))
            .Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_').ToArray()).ToLowerInvariant();
        if (id.Length == 0) id = "papka";
        _cfg.Folders.Add(new SyncFolder { Id = id, Path = picked });
        var error = await ConfigApply.SaveAsync(_cfg);
        if (error is not null)
        {
            _cfg.Folders.RemoveAll(f => f.Path == picked);
            await MessageAsync("Не сохранено", error);
            return;
        }
        _dirty = false;
        await MessageAsync("Готово", $"Папка {picked} синхронизируется. Чтобы добавить другой компьютер, " +
                                     "поставьте на него Roy и нажмите здесь «Пригласить устройство».");
        await RefreshAsync();
    }

    // ---------- Папки ----------

    private async Task RenderFoldersAsync(int token)
    {
        var sync = await _agent.SyncAsync() ?? [];
        var fleet = await _agent.FleetAsync();
        if (token != _render) return;
        if (_cfg is null) { Page.Children.Add(Note("Настройки не загружены.")); return; }

        Page.Children.Add(Header("Папки"));
        Page.Children.Add(Note("Список папок и исключения общие: добавленная или убранная здесь папка добавится или уберётся на всех устройствах. " +
                               "Путь на каждом устройстве свой; можно с переменными: %USERPROFILE%\\Documents, %DESKTOP%, %ONEDRIVE%."));

        // Этап 7: папки, добавленные на других устройствах. Путь выбирается здесь, поэтому подключаются вручную.
        foreach (var o in Roy.Core.Fleet.FleetStore.Offered(fleet is { Version: > 0 } ? fleet : null, _cfg))
        {
            var accept = new Button { Content = "Подключить" };
            accept.Click += async (_, _) =>
            {
                _cfg.Folders.Add(new SyncFolder { Id = o.Id, Path = o.Path });
                MarkDirty();
                await RenderAsync();
            };
            Page.Children.Add(Card(new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    Text($"Папка «{o.Id}» добавлена на другом устройстве"),
                    Note($"Путь там: {o.Path}. После «Подключить» его можно поменять и сохранить."),
                    accept,
                },
            }));
        }

        foreach (var f in _cfg.Folders.ToList())
        {
            var card = new StackPanel { Spacing = 6 };

            var id = new TextBox { Header = "Код папки (латиница, цифры, - и _)", Text = f.Id };
            id.TextChanged += (_, _) => { f.Id = id.Text; MarkDirty(); };

            var resolved = Note(Resolve(f.Path));
            var path = new TextBox { Header = "Путь на этом компьютере", Text = f.Path };
            path.TextChanged += (_, _) => { f.Path = path.Text; resolved.Text = Resolve(f.Path); MarkDirty(); };

            var browse = new Button { Content = "Обзор…" };
            browse.Click += async (_, _) =>
            {
                if (await PickFolderAsync() is { } picked) path.Text = picked;
            };
            var remove = new Button { Content = "Убрать из синхронизации" };
            remove.Click += async (_, _) =>
            {
                if (!await ConfirmAsync("Убрать папку?",
                        $"Папка «{f.Id}» перестанет синхронизироваться на всех устройствах. Файлы на диске останутся как есть.",
                        "Убрать")) return;
                _cfg.Folders.Remove(f);
                MarkDirty();
                await RenderAsync();
            };

            card.Children.Add(id);
            card.Children.Add(path);
            card.Children.Add(resolved);
            card.Children.Add(Buttons(browse, remove));

            if (sync.FirstOrDefault(s => string.Equals(s.Id, f.Id, StringComparison.OrdinalIgnoreCase)) is { } st)
            {
                var ok = st.Peers.Count(p => p.Ok);
                card.Children.Add(Note(
                    (st.Exists ? $"Файлов: {st.Files}" : "Папка не найдена на диске") +
                    (st.LastScan is { } ls ? $" · проверена {Time(ls)}" : "") +
                    $" · узлов на связи: {ok} из {st.Peers.Count}" +
                    (st.Conflicts > 0 ? $" · конфликтов: {st.Conflicts}" : "") +
                    " · история: " + (st.History switch
                    {
                        "archive" => "хранит все версии (архив)",
                        "holder" => "хранит версии за всех",
                        "buffer" => "отдаёт версии архиву",
                        _ => "—",
                    })));
                if (st.Warning is { Length: > 0 } w) card.Children.Add(Note("⚠ " + w));
                if (st.Busy is { Count: > 0 } busy)
                    card.Children.Add(Note($"Ждут, пока программа их отпустит ({busy.Count}): " +
                        string.Join(", ", busy.Take(5)) + (busy.Count > 5 ? " …" : "")));
            }
            else
            {
                card.Children.Add(Note("Новая папка — начнёт синхронизироваться после сохранения."));
            }
            Page.Children.Add(Card(card));
        }

        var add = new Button { Content = "Добавить папку" };
        add.Click += async (_, _) =>
        {
            var picked = await PickFolderAsync();
            var name = picked is null ? "" : new string(Path.GetFileName(picked.TrimEnd('\\'))
                .Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_').ToArray()).ToLowerInvariant();
            _cfg.Folders.Add(new SyncFolder { Id = name, Path = picked ?? "" });
            MarkDirty();
            await RenderAsync();
        };
        Page.Children.Add(add);

        Page.Children.Add(Header("Исключения"));
        Page.Children.Add(Note("Какие файлы не синхронизировать, по одной маске в строке. Например: *.tmp, ~$*, node_modules/"));
        var exclude = new TextBox
        {
            Text = string.Join("\r", _cfg.Exclude), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 80, PlaceholderText = "*.tmp",
        };
        exclude.TextChanged += (_, _) => { _cfg.Exclude = Lines(exclude.Text); MarkDirty(); };
        Page.Children.Add(exclude);

        Page.Children.Add(SaveBar());
    }

    // ---------- История и конфликты ----------

    private async Task RenderHistoryAsync(int token)
    {
        var conflicts = await _agent.ConflictsAsync() ?? [];
        if (token != _render) return;

        Page.Children.Add(Header("Конфликты"));
        if (conflicts.Count == 0)
            Page.Children.Add(Note("Конфликтов нет."));
        else
        {
            Page.Children.Add(Note("Файл одновременно изменили на двух устройствах. Оставлены обе версии: " +
                                   "основная и копия с пометкой «конфликт». Сравните, оставьте нужное, лишнюю копию удалите сами."));
            foreach (var c in conflicts)
            {
                var open = new Button { Content = "Показать" };
                open.Click += (_, _) => ShowInExplorer(c.Folder, c.Path);
                Page.Children.Add(Card(new StackPanel
                {
                    Spacing = 4,
                    Children = { Text(c.Path), Note($"{c.Folder} · {Size(c.Size)} · {Time(c.Modified)}"), open },
                }));
            }
        }

        Page.Children.Add(Header("История версий"));
        var folders = _status!.Folders.Select(f => f.Id).ToList();
        if (folders.Count == 0) { Page.Children.Add(Note("Папки ещё не добавлены (вкладка «Папки»).")); return; }

        var folder = new ComboBox { Header = "Папка", ItemsSource = folders, SelectedIndex = 0, MinWidth = 200 };
        var query = new TextBox { Header = "Имя файла (часть)", PlaceholderText = "отчёт.docx" };
        var find = new Button { Content = "Найти" };
        var results = new StackPanel { Spacing = 6 };

        async Task SearchAsync()
        {
            results.Children.Clear();
            if (folder.SelectedItem is not string fid) return;
            var files = await _agent.FilesAsync(fid, query.Text) ?? [];
            if (files.Count == 0) { results.Children.Add(Note("Ничего не найдено.")); return; }
            foreach (var file in files.Take(50))
            {
                var versions = new Button { Content = "Версии" };
                var holder = new StackPanel { Spacing = 4 };
                versions.Click += async (_, _) => await ShowVersionsAsync(holder, fid, file.Path);
                results.Children.Add(Card(new StackPanel
                {
                    Spacing = 4,
                    Children = { Text(file.Path), Note($"{Size(file.Size)} · изменён {Time(file.Modified)}"), versions, holder },
                }));
            }
            if (files.Count > 50) results.Children.Add(Note($"Показаны первые 50 из {files.Count}. Уточните имя."));
        }

        find.Click += async (_, _) => await SearchAsync();
        query.KeyDown += async (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) await SearchAsync(); };

        Page.Children.Add(folder);
        Page.Children.Add(query);
        Page.Children.Add(find);
        Page.Children.Add(results);
    }

    private async Task ShowVersionsAsync(StackPanel holder, string folder, string path)
    {
        holder.Children.Clear();
        holder.Children.Add(Note("Ищу версии на всех устройствах на связи…"));
        List<FileVersionInfo> list;
        try { list = await _agent.HistoryAsync(folder, path) ?? []; }
        catch (Exception ex) { holder.Children.Clear(); holder.Children.Add(Note($"Ошибка: {ex.Message}")); return; }

        holder.Children.Clear();
        if (list.Count == 0) { holder.Children.Add(Note("Старых версий нет.")); return; }
        foreach (var v in list)
        {
            var restore = new Button { Content = "Восстановить" };
            restore.Click += async (_, _) =>
            {
                if (!await ConfirmAsync("Восстановить версию?",
                        $"{path}\nверсия от {Time(v.Saved)} ({v.Node}).\n\nТекущий файл сохранится в истории, " +
                        "восстановленный разойдётся по всем устройствам.", "Восстановить")) return;
                restore.IsEnabled = false;
                var r = await _agent.RestoreAsync(folder, path, v.Id, v.Node);
                await MessageAsync(r.Ok ? "Готово" : "Не получилось", r.Message);
                restore.IsEnabled = true;
            };
            holder.Children.Add(Row("•", $"{Time(v.Saved)} · {Size(v.Size)}", v.Node ?? "", 1, restore));
        }
    }

    // ---------- Управление ----------

    private void RenderManage()
    {
        if (_cfg is null) { Page.Children.Add(Note("Настройки не загружены.")); return; }
        var c = _cfg;

        Page.Children.Add(Header("Этот компьютер"));
        var name = new TextBox { Header = "Имя в сети", Text = c.NodeName };
        name.TextChanged += (_, _) => { c.NodeName = name.Text; MarkDirty(); };
        Page.Children.Add(name);

        var role = new ComboBox { Header = "Роль", MinWidth = 260, Items = { "Рабочий (ПК)", "Архив (полная копия и история)" } };
        role.SelectedIndex = c.NodeRole == NodeRoles.Archive ? 1 : 0;
        role.SelectionChanged += (_, _) => { c.NodeRole = role.SelectedIndex == 1 ? NodeRoles.Archive : NodeRoles.Worker; MarkDirty(); };
        Page.Children.Add(role);

        var me = Environment.UserName;
        var ssh = new ToggleSwitch
        {
            Header = "Разрешить управлять этим ПК по SSH с других устройств Roy",
            IsOn = c.SshUser.Length > 0, OnContent = $"Да, вход под «{(c.SshUser.Length > 0 ? c.SshUser : me)}»", OffContent = "Нет",
        };
        ssh.Toggled += (_, _) => { c.SshUser = ssh.IsOn ? me : ""; MarkDirty(); };
        Page.Children.Add(ssh);
        Page.Children.Add(Note("Включает OpenSSH Server Windows и пускает только из сети Tailscale и только с ключом вашей сети Roy " +
                               "(пароль не нужен). Первое включение ставит компонент Windows — это может занять несколько минут."));
        var remote = new Button { Content = "Установить TailRemote" };
        ToolTipService.SetToolTip(remote, "Удалённый рабочий стол через Tailscale. Скачает и откроет установщик на этом ПК.");
        remote.Click += async (_, _) =>
        {
            remote.IsEnabled = false;
            try { await SshSetup.InstallTailRemoteHereAsync(); }
            catch (Exception ex) { await MessageAsync("TailRemote", "Не удалось скачать: " + ex.Message); }
            remote.IsEnabled = true;
        };
        Page.Children.Add(Buttons(remote,
            new HyperlinkButton { Content = "tailremote.com", NavigateUri = new Uri(SshSetup.TailRemoteSite) }));

        if (!Portable.On)
        {
            Page.Children.Add(Header("Обслуживание"));
            var tools = new Button { Content = "Диагностика · Обновить · Переустановить · Удалить" };
            tools.Click += (_, _) =>
            {
                var ps1 = Path.Combine(AppContext.BaseDirectory, "..", "agent", "roy-tools.ps1");
                if (!File.Exists(ps1)) { _ = MessageAsync("Обслуживание", "Не найден " + Path.GetFullPath(ps1)); return; }
                Process.Start(new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{Path.GetFullPath(ps1)}\"") { UseShellExecute = false, CreateNoWindow = true });
            };
            Page.Children.Add(tools);
            Page.Children.Add(Note("Обновление и переустановка скачивают актуальную версию с GitHub. Удаление спросит подтверждение дважды; папки с файлами не удаляются."));
        }

        Page.Children.Add(Number("Приоритет хранения истории (если архивов нет на связи; больше — важнее)", c.Priority, 0, 100,
            v => c.Priority = v));

        Page.Children.Add(Header("Связь (общие настройки для всех устройств, кроме адресов вручную)"));
        Page.Children.Add(Toggle("Искать устройства в локальной сети", c.LanDiscovery, v => c.LanDiscovery = v));
        Page.Children.Add(Toggle("Искать устройства через Tailscale", c.TailscalePeers, v => c.TailscalePeers = v));
        Page.Children.Add(Toggle("Пересылать данные между устройствами, которые не видят друг друга", c.Relay, v => c.Relay = v));
        var peers = new TextBox
        {
            Header = "Адреса устройств вручную (необязательно), по одному в строке",
            Text = string.Join("\r", c.Peers), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 60, PlaceholderText = "nas:47800",
        };
        peers.TextChanged += (_, _) => { c.Peers = Lines(peers.Text); MarkDirty(); };
        Page.Children.Add(peers);
        Page.Children.Add(Number("Проверять устройства раз в, секунд", c.SyncIntervalSeconds, 5, 3600, v => c.SyncIntervalSeconds = v));

        Page.Children.Add(Header("История (общие настройки для всех устройств)"));
        Page.Children.Add(Number("Хранить старые версии, дней", c.HistoryDays, 1, 3650, v => c.HistoryDays = v));
        Page.Children.Add(Number("Держать версии на этом ПК, пока их не заберёт архив, часов", c.HistoryBufferHours, 1, 720,
            v => c.HistoryBufferHours = v));

        Page.Children.Add(Header("Ключ сети"));
        Page.Children.Add(Note("Один ключ на всех устройствах. Чтобы добавить новое устройство: скопируйте ключ здесь " +
                               "и вставьте его на новом устройстве в поле ниже."));
        var copy = new Button { Content = "Скопировать ключ сети" };
        copy.Click += async (_, _) =>
        {
            var code = await ConfigApply.RunElevatedAsync(ConfigApply.CopyKeyArg, !Portable.On);
            await MessageAsync("Ключ сети", code == 0
                ? "Ключ скопирован в буфер обмена. Не пересылайте его в открытых чатах."
                : "Не удалось скопировать (нужны права администратора).");
        };
        Page.Children.Add(copy);
        var key = new PasswordBox { Header = "Присоединиться к другой сети: вставьте её ключ", PlaceholderText = "оставьте пустым, чтобы не менять" };
        key.PasswordChanged += (_, _) => { c.NetworkKey = key.Password.Trim(); MarkDirty(); };
        Page.Children.Add(key);

        RenderUpdates(c);

        Page.Children.Add(SaveBar());
    }

    // ---------- Обновления (этап 7) ----------

    private void RenderUpdates(NodeConfig c)
    {
        Page.Children.Add(Header("Обновления"));
        Page.Children.Add(Note("Обновления подписывает один управляющий ПК своим ключом. Остальные устройства ставят только то, " +
                               "что подписано этим ключом, — ключа сети для этого недостаточно."));

        var trusted = new TextBox
        {
            Header = "Ключ обновлений, которому доверяет это устройство", Text = c.UpdateKey,
            PlaceholderText = "вставьте открытый ключ с управляющего ПК", TextWrapping = TextWrapping.Wrap,
        };
        trusted.TextChanged += (_, _) => { c.UpdateKey = trusted.Text.Trim(); MarkDirty(); };
        Page.Children.Add(trusted);

        if (!UpdateSigning.HasKey)
        {
            var make = new Button { Content = "Сделать этот ПК управляющим" };
            make.Click += async (_, _) =>
            {
                if (!await ConfirmAsync("Создать ключ подписи?",
                        "На этом ПК появится закрытый ключ подписи обновлений (зашифрован для вашей учётной записи Windows). " +
                        "Его открытую часть нужно один раз вставить на остальных устройствах в поле «Ключ обновлений».",
                        "Создать")) return;
                c.UpdateKey = UpdateSigning.CreateOrGetPublicKey();
                MarkDirty();
                await MessageAsync("Ключ создан", "Нажмите «Сохранить», затем скопируйте открытый ключ на остальные устройства.");
                await RenderAsync();
            };
            Page.Children.Add(make);
            return;
        }

        var copy = new Button { Content = "Скопировать открытый ключ" };
        copy.Click += async (_, _) =>
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(UpdateSigning.PublicKey());
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            await MessageAsync("Открытый ключ", "Скопирован. Вставьте его на каждом устройстве в поле «Ключ обновлений» и сохраните. " +
                                                "Открытый ключ не секретный.");
        };
        var send = new Button { Content = "Отправить обновление…" };
        send.Click += async (_, _) => await SendUpdateAsync();
        Page.Children.Add(Note("Этот ПК управляющий: на нём есть ключ подписи."));
        Page.Children.Add(Buttons(copy, send));
    }

    private async Task SendUpdateAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".zip");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (await picker.PickSingleFileAsync() is not { } file) return;

        UpdateSigning.Package pkg;
        try { pkg = await Task.Run(() => UpdateSigning.Prepare(file.Path)); }
        catch (Exception ex) { await MessageAsync("Не подходит", ex.Message); return; }

        var peers = await _agent.PeersAsync() ?? [];
        var boxes = new List<CheckBox>();
        var list = new StackPanel { Spacing = 2 };
        void Add(string node, string? ver, bool online)
        {
            var newer = ver is null || Roy.Core.Fleet.UpdatePackage.IsNewer(pkg.Version, ver);
            var cb = new CheckBox
            {
                Content = $"{node} · {(ver is null ? "версия неизвестна" : "v" + ver)}" + (online ? "" : " · не на связи"),
                Tag = node, IsEnabled = online && newer, IsChecked = online && newer,
            };
            boxes.Add(cb);
            list.Children.Add(cb);
        }
        Add(_status!.NodeName, _status.Version, true);
        foreach (var p in peers.OrderBy(p => p.Node, StringComparer.OrdinalIgnoreCase)) Add(p.Node, p.Version, p.Online);

        var dialog = new ContentDialog
        {
            Title = $"Обновить до v{pkg.Version}",
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        Note("Отметьте устройства. Каждое проверит подпись, скачает агент с этого ПК и перезапустит службу. " +
                             "Серверы в Docker так не обновляются — им нужен новый архив roy-server."),
                        list,
                    },
                },
            },
            PrimaryButtonText = "Отправить", CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var targets = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
        if (targets.Count == 0) return;
        try
        {
            var results = await _agent.PublishUpdateAsync(pkg, targets);
            await MessageAsync("Обновление отправлено", results.Count == 0 ? "Нет ответа от службы."
                : string.Join(Environment.NewLine, results.Select(r => $"{(r.Ok ? "✓" : "✗")} {r.Node}: {r.Message}")) +
                  Environment.NewLine + Environment.NewLine + "Новые версии появятся во вкладке «Устройства» после перезапуска.");
        }
        catch (Exception ex) { await MessageAsync("Не отправлено", ex.Message); }
    }

    // ---------- Сохранение ----------

    private void MarkDirty() => _dirty = true;

    private UIElement SaveBar()
    {
        var save = new Button { Content = "Сохранить", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var cancel = new Button { Content = "Отменить изменения" };
        var note = Note(Portable.On ? "Переносная версия: настройки сохраняются в папке data рядом с программой." : "Сохранение попросит права администратора и перезапустит службу Roy.");
        save.Click += async (_, _) =>
        {
            if (_cfg is null) return;
            save.IsEnabled = false;
            var error = await ConfigApply.SaveAsync(_cfg);
            save.IsEnabled = true;
            if (error is not null) { await MessageAsync("Не сохранено", error); return; }
            _dirty = false;
            _cfg.NetworkKey = "";
            await MessageAsync("Сохранено", Portable.On ? "Настройки сохранены, агент перезапущен." : "Настройки сохранены, служба перезапущена.");
            await RefreshAsync();
        };
        cancel.Click += async (_, _) => { _dirty = false; await RefreshAsync(); };
        return new StackPanel { Spacing = 6, Margin = new Thickness(0, 12, 0, 0), Children = { Buttons(save, cancel), note } };
    }

    // ---------- Мелочи ----------

    private static TextBlock Header(string text) =>
        new() { Text = text, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], Margin = new Thickness(0, 8, 0, 0) };

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static TextBlock Note(string text) => new() { Text = text, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };

    private static Border Card(UIElement child) => new()
    {
        Child = child,
        Padding = new Thickness(12),
        CornerRadius = new CornerRadius(6),
        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
    };

    private static StackPanel Buttons(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    private static Grid Row(string mark, string title, string detail, double opacity = 1, UIElement? action = null)
    {
        var g = new Grid { ColumnSpacing = 10, Opacity = opacity };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var m = new TextBlock { Text = mark, VerticalAlignment = VerticalAlignment.Center };
        var t = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var d = new TextBlock { Text = detail, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(t, 1);
        Grid.SetColumn(d, 2);
        g.Children.Add(m);
        g.Children.Add(t);
        g.Children.Add(d);
        if (action is FrameworkElement a)
        {
            Grid.SetColumn(a, 3);
            g.Children.Add(a);
        }
        return g;
    }

    private ToggleSwitch Toggle(string header, bool value, Action<bool> set)
    {
        var t = new ToggleSwitch { Header = header, IsOn = value, OnContent = "Да", OffContent = "Нет" };
        t.Toggled += (_, _) => { set(t.IsOn); MarkDirty(); };
        return t;
    }

    private NumberBox Number(string header, int value, int min, int max, Action<int> set)
    {
        var n = new NumberBox
        {
            Header = header, Value = value, Minimum = min, Maximum = max, SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 160,
        };
        n.ValueChanged += (_, _) => { if (!double.IsNaN(n.Value)) { set((int)Math.Round(n.Value)); MarkDirty(); } };
        return n;
    }

    private static List<string> Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Путь не указан";
        var p = ConfigLoader.ExpandPath(path);
        return (Directory.Exists(p) ? "→ " : "→ (будет создана) ") + p;
    }

    private static string Time(DateTimeOffset t) => t.ToLocalTime().ToString("dd.MM.yyyy HH:mm");

    private static string Size(long b) => b switch
    {
        < 1024 => $"{b} Б",
        < 1024 * 1024 => $"{b / 1024.0:0.#} КБ",
        < 1024L * 1024 * 1024 => $"{b / 1024.0 / 1024:0.#} МБ",
        _ => $"{b / 1024.0 / 1024 / 1024:0.##} ГБ",
    };

    private void ShowInExplorer(string folder, string rel)
    {
        var root = _status?.Folders.FirstOrDefault(f => string.Equals(f.Id, folder, StringComparison.OrdinalIgnoreCase))?.ResolvedPath;
        if (root is null) return;
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
    }

    private async Task<string?> PickFolderAsync()
    {
        // Новый выбор папки Windows App SDK 1.8: работает и без MSIX-пакета (старый Windows.Storage молча не открывался)
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id);
            var r = await picker.PickSingleFolderAsync();
            return r?.Path;
        }
        catch (Exception ex)
        {
            await MessageAsync("Выбор папки", "Не удалось открыть выбор папки: " + ex.Message);
            return null;
        }
    }

    private async Task<bool> ConfirmAsync(string title, string text, string ok)
    {
        var d = new ContentDialog
        {
            Title = title, Content = text, PrimaryButtonText = ok, CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot,
        };
        return await d.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task MessageAsync(string title, string text)
    {
        var d = new ContentDialog { Title = title, Content = text, CloseButtonText = "OK", XamlRoot = Root.XamlRoot };
        await d.ShowAsync();
    }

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
