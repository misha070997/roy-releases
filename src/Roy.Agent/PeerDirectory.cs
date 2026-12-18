using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Roy.Core;
using Roy.Core.Config;
using Roy.Core.Discovery;
using Roy.Core.Tailscale;

namespace Roy.Agent;

/// <summary>
/// Этап 2: где находятся другие узлы.
/// Адреса-кандидаты: peers из конфига, устройства Tailscale, UDP-маяки в локальной сети.
/// Каждый кандидат пингуется подписанным /api/hello; у узла выбирается самый быстрый путь.
/// </summary>
public sealed class PeerDirectory(NodeConfig cfg, TailscaleMonitor ts, FleetState fleet, ILogger<PeerDirectory> log) : BackgroundService
{
    private static readonly TimeSpan Round = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HintTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FailedRetry = TimeSpan.FromMinutes(1);
    private const int MaxCandidates = 128;
    /// <summary>Сколько пересылок допускается в цепочке (A → C → D → B).</summary>
    public const int MaxHops = 3;
    public const string HopsHeader = "X-Roy-Hops";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly HttpClient RelayHttp = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly string Version =
        typeof(PeerDirectory).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly Lock _lock = new();
    private readonly Dictionary<Uri, Candidate> _candidates = new();
    private readonly Dictionary<string, NodeState> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Role, int Priority)> _info = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<NodeReach>> _reach = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Version, string? Fleet)> _meta = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Uri, DateTimeOffset> _foreign = new();
    private readonly Dictionary<string, string?> _ssh = new(StringComparer.OrdinalIgnoreCase);
    private List<Uri> _tailnet = [];

    /// <summary>
    /// Куда стучаться с кодом подключения: устройства Tailscale на связи, Roy из других сетей в локальной сети
    /// и адреса из конфига. Узлы своей сети не нужны — с ними уже есть связь.
    /// </summary>
    public List<Uri> PairCandidates()
    {
        var now = DateTimeOffset.Now;
        lock (_lock)
        {
            foreach (var (u, t) in _foreign.ToList())
                if (now - t > HintTtl) _foreign.Remove(u);
            var own = _candidates.Values.Where(c => c.Ok || c.Self).Select(c => c.Uri).ToHashSet();
            return _foreign.Keys.Concat(_tailnet)
                .Concat(cfg.Peers.Select(ConfigLoader.TryPeerUri).OfType<Uri>())
                .Distinct().Where(u => !own.Contains(u)).Take(MaxCandidates).ToList();
        }
    }

    /// <summary>Узлы на связи с ролью и приоритетом (этап 4: кто хранит историю).</summary>
    public List<(string Node, string Role, int Priority)> OnlineRoles()
    {
        lock (_lock)
            return _nodes.Values.Where(n => n.Best is not null).Select(n =>
            {
                var i = _info.TryGetValue(n.Name, out var x) ? x : (Role: NodeRoles.Worker, Priority: 0);
                return (n.Name, i.Role, i.Priority);
            }).ToList();
    }

    /// <summary>Узлы на связи и лучший адрес каждого.</summary>
    public List<(string Node, Uri Address)> Online()
    {
        lock (_lock)
            return _nodes.Values.Where(n => n.Best is not null).Select(n => (n.Name, n.Best!)).ToList();
    }

    /// <summary>Этап 7: у кого на связи какие общие настройки (метка «номер:узел»).</summary>
    public List<(string Node, Uri Address, string? Fleet)> OnlineFleet()
    {
        lock (_lock)
            return _nodes.Values.Where(n => n.Best is not null)
                .Select(n => (n.Name, n.Best!, _meta.TryGetValue(n.Name, out var m) ? m.Fleet : null)).ToList();
    }

    public NodeHello Hello(string nonce) =>
        new(cfg.NodeName, cfg.NodeRole, Version, RoyAuth.HelloProof(cfg.NetworkKey, nonce, cfg.NodeName), cfg.Priority, Reach(), fleet.Current?.Stamp,
            string.IsNullOrWhiteSpace(cfg.SshUser) ? null : cfg.SshUser);

    /// <summary>Кого видим мы — соседи по этому списку строят пути через нас (если пересылка включена).</summary>
    private List<NodeReach> Reach()
    {
        if (!cfg.Relay) return [];
        lock (_lock)
            return _nodes.Values.Where(n => n.Best is not null).Select(n =>
            {
                var i = _info.TryGetValue(n.Name, out var x) ? x : (Role: NodeRoles.Worker, Priority: 0);
                return new NodeReach(n.Name, n.Ms ?? 1000, n.Hops, i.Role, i.Priority, n.RelayVia);
            }).ToList();
    }

    public List<PeerNodeStatus> GetStatus()
    {
        lock (_lock)
        {
            return _nodes.Values.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Select(n =>
            {
                var routes = _candidates.Values.Where(c => string.Equals(c.Node, n.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(c => new PeerRouteStatus(c.Uri.Authority, c.Via, c.Ok, c.LatencyMs, c.Error)).ToList();
                var best = n.Best is null || n.RelayVia is not null ? null : _candidates.GetValueOrDefault(n.Best);
                return new PeerNodeStatus(n.Name, n.Best is not null, n.Best?.Authority,
                    n.RelayVia is null ? best?.Via : "relay", n.Ms, n.LastSeen, routes, n.RelayVia,
                    _meta.TryGetValue(n.Name, out var m) ? m.Version : null, _ssh.GetValueOrDefault(n.Name));
            }).ToList();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        var lan = cfg.LanDiscovery ? RunLanAsync(ct) : Task.CompletedTask;
        while (!ct.IsCancellationRequested)
        {
            try { await RoundAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogError(ex, "Поиск узлов: ошибка"); }
            try { await Task.Delay(Round, ct); } catch (OperationCanceledException) { break; }
        }
        await lan;
    }

    // ---------- этап 5: пересылка запросов ----------

    /// <summary>
    /// /relay/{узел}/api/... — переслать подписанный запрос узлу, которого спрашивающий не видит.
    /// Подпись проверена на входе; дальше запрос подписывается заново (ключ у всех узлов один).
    /// Если и мы видим узел только через другой, запрос уйдёт дальше по цепочке.
    /// </summary>
    public async Task RelayAsync(HttpContext ctx, string node)
    {
        var res = ctx.Response;
        if (!cfg.Relay) { res.StatusCode = StatusCodes.Status403Forbidden; return; }

        _ = int.TryParse(ctx.Request.Headers[HopsHeader].ToString(), out var hops);
        if (hops >= MaxHops) { res.StatusCode = StatusCodes.Status508LoopDetected; return; }

        // Хвост берём из исходной строки запроса, чтобы не менять экранирование пути и параметров.
        var raw = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        var cut = raw.StartsWith("/relay/", StringComparison.Ordinal) ? raw.IndexOf('/', 7) : -1;
        var rest = cut < 0 ? "" : raw[(cut + 1)..];
        if (!rest.StartsWith("api/", StringComparison.Ordinal) || rest.StartsWith("api/local", StringComparison.OrdinalIgnoreCase) || rest.Contains("..") ||
            string.Equals(node, cfg.NodeName, StringComparison.OrdinalIgnoreCase))
        { res.StatusCode = StatusCodes.Status400BadRequest; return; }

        var target = Online().FirstOrDefault(p => string.Equals(p.Node, node, StringComparison.OrdinalIgnoreCase)).Address;
        if (target is null) { res.StatusCode = StatusCodes.Status502BadGateway; return; }

        var method = new HttpMethod(ctx.Request.Method);
        var url = new Uri(target, rest);
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add(RoyAuth.Header, RoyAuth.SignRequest(cfg.NetworkKey, method.Method, url.PathAndQuery));
        req.Headers.Add(HopsHeader, (hops + 1).ToString());
        try
        {
            using var resp = await RelayHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            res.StatusCode = (int)resp.StatusCode;
            if (resp.Content.Headers.ContentType is { } type) res.ContentType = type.ToString();
            if (resp.Content.Headers.ContentLength is { } len) res.ContentLength = len;
            await resp.Content.CopyToAsync(res.Body, ctx.RequestAborted);
        }
        catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested && !res.HasStarted)
        {
            log.LogDebug("Пересылка к {Node} не удалась: {Error}", node, ex.Message);
            res.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    // ---------- раунд: собрать кандидатов и пропинговать ----------

    private async Task RoundAsync(CancellationToken ct)
    {
        foreach (var p in cfg.Peers)
            if (ConfigLoader.TryPeerUri(p) is { } u) AddHint(u, permanent: true);

        if (ts.Current is { Running: true, ExePath: { } exe })
        {
            var list = await TailscaleProbe.ListPeersAsync(exe, ct);
            if (list.Count == 0) list = ts.Pushed;
            var online = list.Where(p => p.Online)
                .Select(p => new Uri($"http://{p.Ip}:{cfg.Port}/")).ToList();
            lock (_lock) _tailnet = online;
            if (cfg.TailscalePeers)
                foreach (var u in online) AddHint(u, permanent: false);
        }

        List<Candidate> due;
        var now = DateTimeOffset.Now;
        lock (_lock)
        {
            foreach (var (u, c) in _candidates.ToList())
                if (!c.Permanent && now - c.LastHint > HintTtl) _candidates.Remove(u);
            due = _candidates.Values.Where(c => c.Ok || c.Node is not null || now >= c.NextTry).ToList();
        }

        await Task.WhenAll(due.Select(c => PingAsync(c, ct)));
        Rebuild();
    }

    private void AddHint(Uri u, bool permanent)
    {
        lock (_lock)
        {
            if (!_candidates.TryGetValue(u, out var c))
            {
                if (_candidates.Count >= MaxCandidates) return;
                _candidates[u] = c = new Candidate(u, Classify(u));
            }
            c.Permanent |= permanent;
            c.LastHint = DateTimeOffset.Now;
        }
    }

    private async Task PingAsync(Candidate c, CancellationToken ct)
    {
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var url = new Uri(c.Uri, $"api/hello?nonce={nonce}");
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add(RoyAuth.Header, RoyAuth.SignRequest(cfg.NetworkKey, "GET", url.PathAndQuery));
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var h = await resp.Content.ReadFromJsonAsync(RoyJsonContext.Default.NodeHello, ct)
                    ?? throw new InvalidDataException("пустой ответ");
            if (!RoyAuth.FixedEquals(RoyAuth.HelloProof(cfg.NetworkKey, nonce, h.Node), h.Proof))
                throw new InvalidDataException("узел не подтвердил ключ сети");
            var ms = (int)sw.ElapsedMilliseconds;
            lock (_lock)
            {
                c.Ok = !string.Equals(h.Node, cfg.NodeName, StringComparison.OrdinalIgnoreCase); // свой адрес — не узел
                c.Self = !c.Ok;
                c.Node = c.Self ? null : h.Node;
                if (!c.Self)
                {
                    _info[h.Node] = (h.Role, h.Priority);
                    _reach[h.Node] = h.Reach?.Take(MaxCandidates).ToList() ?? [];
                    _meta[h.Node] = (h.Version, h.Fleet);
                    _ssh[h.Node] = h.Ssh is { Length: > 0 and <= 64 } s ? s : null;
                }
                if (c.Self) c.NextTry = DateTimeOffset.Now + TimeSpan.FromHours(1);
                c.LatencyMs = c.LatencyMs is { } old ? (old + ms) / 2 : ms; // сглаживание скачков
                c.Error = null;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            lock (_lock)
            {
                c.Ok = false;
                c.LatencyMs = null;
                c.Error = ex is TaskCanceledException ? "нет ответа" : ex.Message;
                c.NextTry = DateTimeOffset.Now + (c.Self ? TimeSpan.FromHours(1) : FailedRetry);
            }
        }
    }

    /// <summary>Лучший путь у каждого узла: прямой с наименьшей задержкой, иначе через другой узел (этап 5).</summary>
    private void Rebuild()
    {
        var events = new List<Action>();
        lock (_lock)
        {
            foreach (var c in _candidates.Values.Where(c => c.Node is not null))
                if (!_nodes.ContainsKey(c.Node!)) _nodes[c.Node!] = new NodeState(c.Node!);

            var old = _nodes.Values.ToDictionary(n => n.Name, n => (n.Best, n.RelayVia), StringComparer.OrdinalIgnoreCase);

            // 1. Прямые пути.
            foreach (var n in _nodes.Values)
            {
                var best = _candidates.Values
                    .Where(c => c.Ok && string.Equals(c.Node, n.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(c => c.LatencyMs ?? int.MaxValue)
                    .FirstOrDefault();

                // Не прыгаем между путями из-за пары миллисекунд: меняем, если новый заметно быстрее.
                if (best is not null && n.Best is not null && n.RelayVia is null && best.Uri != n.Best &&
                    _candidates.TryGetValue(n.Best, out var cur) && cur.Ok &&
                    cur.LatencyMs - best.LatencyMs < 5)
                    best = cur;

                n.Best = best?.Uri;
                n.RelayVia = null;
                n.Ms = best?.LatencyMs;
                n.Hops = best is null ? 0 : 1;
                if (best is not null) n.LastSeen = DateTimeOffset.Now;
            }

            // Ответы пропавших узлов больше не в счёт.
            foreach (var name in _reach.Keys.ToList())
                if (!_nodes.TryGetValue(name, out var rn) || rn.Best is null) _reach.Remove(name);

            // 2. Узлы без прямой связи — через соседа, который их видит (цепочка A → C → B).
            var direct = _nodes.Values.Where(n => n.Best is not null).ToList();
            var routes = new Dictionary<string, (NodeState R, NodeReach X, int Cost)>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in direct)
            {
                if (!_reach.TryGetValue(r.Name, out var list)) continue;
                foreach (var x in list)
                {
                    if (string.Equals(x.Node, cfg.NodeName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(x.Via, cfg.NodeName, StringComparison.OrdinalIgnoreCase)) continue; // путь через нас же
                    if (x.Hops >= MaxHops || x.Node.Length is 0 or > 64) continue;
                    if (_nodes.TryGetValue(x.Node, out var xn) && xn.Best is not null) continue; // есть прямая связь
                    var cost = (r.Ms ?? 1000) + Math.Max(0, x.Ms);
                    // Держимся прежнего посредника, пока он справляется.
                    if (old.TryGetValue(x.Node, out var o) && string.Equals(o.RelayVia, r.Name, StringComparison.OrdinalIgnoreCase))
                        cost -= 5;
                    if (!routes.TryGetValue(x.Node, out var have) || cost < have.Cost) routes[x.Node] = (r, x, cost);
                }
            }
            foreach (var (name, (r, x, cost)) in routes)
            {
                if (!_nodes.TryGetValue(name, out var n)) _nodes[name] = n = new NodeState(name);
                n.Best = new Uri(r.Best!, $"relay/{Uri.EscapeDataString(name)}/");
                n.RelayVia = r.Name;
                n.Ms = Math.Max(0, cost);
                n.Hops = x.Hops + 1;
                n.LastSeen = DateTimeOffset.Now;
                _info[name] = (x.Role, x.Priority);
            }

            foreach (var n in _nodes.Values)
            {
                var (ob, ov) = old.GetValueOrDefault(n.Name);
                var name = n.Name;
                var addr = n.RelayVia is null ? n.Best?.Authority : $"через {n.RelayVia}";
                var ms = n.Ms;
                if (ob is null && n.Best is not null)
                    events.Add(() => log.LogInformation("Узел {Node} на связи: {Addr} ({Ms} мс)", name, addr, ms));
                else if (ob is not null && n.Best is null)
                    events.Add(() => log.LogWarning("Узел {Node} пропал из сети", name));
                else if (ob is not null && n.Best is not null && (ob != n.Best || ov != n.RelayVia))
                    events.Add(() => log.LogInformation("Узел {Node}: путь сменён на {Addr} ({Ms} мс)", name, addr, ms));
            }
        }
        foreach (var e in events) e();
    }

    private static string Classify(Uri u)
    {
        if (!IPAddress.TryParse(u.Host, out var ip)) return "config";
        var b = ip.GetAddressBytes();
        // 100.64.0.0/10 — адреса Tailscale
        return b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 64 ? "tailscale" : "lan";
    }

    // ---------- UDP-маяки в локальной сети ----------

    private async Task RunLanAsync(CancellationToken ct)
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, cfg.DiscoveryPort));
        }
        catch (Exception ex)
        {
            log.LogWarning("Поиск в локальной сети недоступен (UDP {Port}): {Error}", cfg.DiscoveryPort, ex.Message);
            return;
        }

        using (udp)
        {
            log.LogInformation("Поиск в локальной сети: UDP {Port}", cfg.DiscoveryPort);
            await Task.WhenAll(SendBeaconsAsync(udp, ct), ReceiveBeaconsAsync(udp, ct));
        }
    }

    private async Task SendBeaconsAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var data = LanBeacon.Build(cfg.NetworkKey, cfg.NodeName, cfg.Port);
            foreach (var addr in BroadcastAddresses())
            {
                try { await udp.SendAsync(data, new IPEndPoint(addr, cfg.DiscoveryPort), ct); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            }
            try { await Task.Delay(Round, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task ReceiveBeaconsAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { continue; } // например, ICMP «порт недоступен» на Windows

            if (!LanBeacon.TryParse(cfg.NetworkKey, r.Buffer, out var node, out var port))
            {
                // Маяк Roy из другой сети: адрес пригодится, чтобы подключиться к ней по коду
                if (LanBeacon.LooksLike(r.Buffer, out var foreignPort))
                    lock (_lock) _foreign[new Uri($"http://{r.RemoteEndPoint.Address}:{foreignPort}/")] = DateTimeOffset.Now;
                continue;
            }
            if (string.Equals(node, cfg.NodeName, StringComparison.OrdinalIgnoreCase)) continue;
            AddHint(new Uri($"http://{r.RemoteEndPoint.Address}:{port}/"), permanent: false);
        }
    }

    /// <summary>Широковещательные адреса всех активных IPv4-сетей (кроме Tailscale и loopback).</summary>
    private static List<IPAddress> BroadcastAddresses()
    {
        var list = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    if (ip[0] == 100 && (ip[1] & 0xC0) == 64) continue;
                    var bc = new byte[4];
                    for (var i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    var a = new IPAddress(bc);
                    if (!list.Contains(a)) list.Add(a);
                }
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    private sealed class Candidate(Uri uri, string via)
    {
        public Uri Uri { get; } = uri;
        public string Via { get; } = via;
        public bool Permanent { get; set; }
        public DateTimeOffset LastHint { get; set; }
        public DateTimeOffset NextTry { get; set; }
        public string? Node { get; set; }
        public bool Self { get; set; }
        public bool Ok { get; set; }
        public int? LatencyMs { get; set; }
        public string? Error { get; set; }
    }

    private sealed class NodeState(string name)
    {
        public string Name { get; } = name;
        public Uri? Best { get; set; }
        public string? RelayVia { get; set; }
        public int? Ms { get; set; }
        public int Hops { get; set; }
        public DateTimeOffset? LastSeen { get; set; }
    }
}
