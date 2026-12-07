using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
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
public sealed class PeerDirectory(NodeConfig cfg, TailscaleMonitor ts, ILogger<PeerDirectory> log) : BackgroundService
{
    private static readonly TimeSpan Round = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HintTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FailedRetry = TimeSpan.FromMinutes(1);
    private const int MaxCandidates = 128;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly string Version =
        typeof(PeerDirectory).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly Lock _lock = new();
    private readonly Dictionary<Uri, Candidate> _candidates = new();
    private readonly Dictionary<string, NodeState> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Role, int Priority)> _info = new(StringComparer.OrdinalIgnoreCase);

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

    public NodeHello Hello(string nonce) =>
        new(cfg.NodeName, cfg.NodeRole, Version, RoyAuth.HelloProof(cfg.NetworkKey, nonce, cfg.NodeName), cfg.Priority);

    public List<PeerNodeStatus> GetStatus()
    {
        lock (_lock)
        {
            return _nodes.Values.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Select(n =>
            {
                var routes = _candidates.Values.Where(c => string.Equals(c.Node, n.Name, StringComparison.OrdinalIgnoreCase))
                    .Select(c => new PeerRouteStatus(c.Uri.Authority, c.Via, c.Ok, c.LatencyMs, c.Error)).ToList();
                var best = n.Best is null ? null : _candidates.GetValueOrDefault(n.Best);
                return new PeerNodeStatus(n.Name, n.Best is not null, n.Best?.Authority, best?.Via, best?.LatencyMs,
                    n.LastSeen, routes);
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

    // ---------- раунд: собрать кандидатов и пропинговать ----------

    private async Task RoundAsync(CancellationToken ct)
    {
        foreach (var p in cfg.Peers)
            if (ConfigLoader.TryPeerUri(p) is { } u) AddHint(u, permanent: true);

        if (cfg.TailscalePeers && ts.Current is { Running: true, ExePath: { } exe })
            foreach (var p in await TailscaleProbe.ListPeersAsync(exe, ct))
                if (p.Online) AddHint(new Uri($"http://{p.Ip}:{cfg.Port}/"), permanent: false);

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
                if (!c.Self) _info[h.Node] = (h.Role, h.Priority);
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

    /// <summary>Лучший путь у каждого узла — с наименьшей задержкой.</summary>
    private void Rebuild()
    {
        var events = new List<Action>();
        lock (_lock)
        {
            foreach (var c in _candidates.Values.Where(c => c.Node is not null))
                if (!_nodes.ContainsKey(c.Node!)) _nodes[c.Node!] = new NodeState(c.Node!);

            foreach (var n in _nodes.Values)
            {
                var best = _candidates.Values
                    .Where(c => c.Ok && string.Equals(c.Node, n.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(c => c.LatencyMs ?? int.MaxValue)
                    .FirstOrDefault();

                // Не прыгаем между путями из-за пары миллисекунд: меняем, если новый заметно быстрее.
                if (best is not null && n.Best is not null && best.Uri != n.Best &&
                    _candidates.TryGetValue(n.Best, out var cur) && cur.Ok &&
                    cur.LatencyMs - best.LatencyMs < 5)
                    best = cur;

                var old = n.Best;
                n.Best = best?.Uri;
                if (best is not null) n.LastSeen = DateTimeOffset.Now;

                var name = n.Name;
                if (old is null && best is not null)
                    events.Add(() => log.LogInformation("Узел {Node} на связи: {Addr} ({Via}, {Ms} мс)", name, best.Uri.Authority, best.Via, best.LatencyMs));
                else if (old is not null && best is null)
                    events.Add(() => log.LogWarning("Узел {Node} пропал из сети", name));
                else if (old is not null && best is not null && old != best.Uri)
                    events.Add(() => log.LogInformation("Узел {Node}: путь сменён на {Addr} ({Via}, {Ms} мс)", name, best.Uri.Authority, best.Via, best.LatencyMs));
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

            if (!LanBeacon.TryParse(cfg.NetworkKey, r.Buffer, out var node, out var port)) continue;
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
        public DateTimeOffset? LastSeen { get; set; }
    }
}
