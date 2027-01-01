using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Ferry.Core;

/// <summary>Everything except the window: finding devices, sending, receiving, and the phone link.</summary>
public sealed partial class Engine : IAsyncDisposable
{
    public const int DefaultPort = 48620;

    readonly string _dataFolder;
    readonly int _preferredPort, _discoveryPort;
    readonly Identity _identity;
    readonly Lock _lock = new(), _saving = new();
    readonly ConcurrentDictionary<string, Peer> _peers = new();
    readonly ConcurrentDictionary<string, Transfer> _transfers = new();
    readonly List<StagedItem> _staged = [];
    readonly CancellationTokenSource _stop = new();
    readonly Discovery _discovery;
    readonly ShareServer _share;
    WebApplication? _server;

    public Settings Settings { get; }
    public string Id => _identity.Id;
    public int Port { get; private set; }
    /// <summary>Set by the window when the firewall stops direct cables from working.</summary>
    public bool CableBlocked { get; set; }
    /// <summary>Transfers whose details the window is showing. Listing every file all the time would be wasteful.</summary>
    public IReadOnlyCollection<string> Watched { get; set; } = [];

    public Engine(string dataFolder, int port = DefaultPort, int discoveryPort = 48619)
    {
        Directory.CreateDirectory(dataFolder);
        (_dataFolder, _preferredPort, _discoveryPort) = (dataFolder, port, discoveryPort);
        _identity = Identity.Load(dataFolder);
        Settings = Settings.Read<Settings>(SettingsPath);
        foreach (var t in Settings.Read<List<HistoryEntry>>(HistoryPath)) _transfers[t.Id] = t.ToTransfer();
        _discovery = new(Id, () => Settings.DeviceName, () => Port, (id, name, ip, p, speed, adapter) => PeerSeen(id, name, ip, p, 12, speed, adapter), discoveryPort);
        _share = new(this);
    }

    string SettingsPath => Path.Combine(_dataFolder, "settings.json");
    string HistoryPath => Path.Combine(_dataFolder, "history.json");

    public async Task StartAsync()
    {
        CleanPartials();
        _server = await Listen(_preferredPort, HandlePeer, secure: true);
        Port = PortOf(_server);
        _discovery.Start();
        _ = Task.Run(KeepAddressesAlive);
        if (Settings.PhoneLink) await _share.StartAsync();
    }

    /// <summary>Starts a web server on the preferred port, or any free one if that is taken.</summary>
    internal async Task<WebApplication> Listen(int port, RequestDelegate handler, bool secure, bool anyone = false)
    {
        for (; ; port = 0)
        {
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.WebHost.UseKestrel(k =>
            {
                k.AddServerHeader = false;
                // Large files on slow links are normal here; stalls are handled by our own read timeout.
                k.Limits.MinRequestBodyDataRate = null;
                k.Limits.MinResponseDataRate = null;
                k.Limits.MaxResponseBufferSize = 2 << 20;
                k.Listen(IPAddress.Any, port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1;
                    if (secure) listen.UseHttps(new HttpsConnectionAdapterOptions
                    {
                        ServerCertificate = _identity.Certificate,
                        SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ClientCertificateMode = anyone ? ClientCertificateMode.NoCertificate : ClientCertificateMode.RequireCertificate,
                        // Certificates are self-made. The fingerprint is the identity, so there is no chain to check.
                        ClientCertificateValidation = (_, _, _) => true,
                    });
                });
            });
            var app = builder.Build();
            app.Run(handler);
            try { await app.StartAsync(); return app; }
            catch (IOException) when (port != 0) { await app.DisposeAsync(); }
        }
    }

    internal static int PortOf(WebApplication app) => new Uri(app.Urls.First().Replace("0.0.0.0", "localhost")).Port;

    // ---- Devices ----

    internal void PeerSeen(string id, string name, IPAddress ip, int port, int seconds, long speed = 0, int adapter = 0)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (_peers.Count > 500 && !_peers.ContainsKey(id)) return;
        var peer = _peers.GetOrAdd(id, i => new Peer(i));
        peer.Name = name;
        peer.Seen(ip, port, seconds, speed, adapter);
        lock (_lock)
            if (Settings.Trusted.TryGetValue(id, out var old) && old != name) { Settings.Trusted[id] = name; SaveSettings(); }
    }

    /// <summary>Connects to an address the user typed: "192.168.1.20", "office-pc" or "192.168.1.20:48620".</summary>
    public async Task<string> ConnectAsync(string address)
    {
        address = address.Trim();
        var (id, name) = await SayHello(address);
        lock (_lock)
            if (!Settings.Addresses.Contains(address)) { Settings.Addresses.Add(address); SaveSettings(); }
        return name;
    }

    async Task<(string Id, string Name)> SayHello(string address)
    {
        if (!Uri.TryCreate("https://" + address, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.PathAndQuery != "/" || uri.UserInfo.Length > 0)
            throw new FormatException("That doesn't look like an address. Try something like 192.168.1.20");
        var port = address.EndsWith(":" + uri.Port) ? uri.Port : DefaultPort;
        var addresses = await Dns.GetHostAddressesAsync(uri.Host, System.Net.Sockets.AddressFamily.InterNetwork, _stop.Token);
        if (addresses.Length == 0) throw new IOException("No device found at that address.");

        string? id = null;
        using var client = Client(null, found => id = found);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(8000);
        using var response = await client.PostAsJsonAsync($"https://{addresses[0]}:{port}/hello", new Hello(Settings.DeviceName, Port), timeout.Token);
        response.EnsureSuccessStatusCode();
        var hello = await response.Content.ReadFromJsonAsync<Hello>(timeout.Token);
        if (id is null || hello is null) throw new IOException("That device didn't answer as Ferry.");
        if (id == Id) throw new FormatException("That's this PC's own address.");
        var name = Names.Clean(hello.Name);
        PeerSeen(id, name, addresses[0], port, 30);
        return (id, name);
    }

    async Task KeepAddressesAlive()
    {
        while (!_stop.IsCancellationRequested)
        {
            string[] addresses;
            lock (_lock) addresses = [.. Settings.Addresses];
            await Task.WhenAll(addresses.Select(async a => { try { await SayHello(a); } catch (Exception) { /* Offline; try again next round. */ } }));
            try { await Task.Delay(10_000, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    public void ForgetAddress(string address)
    {
        lock (_lock) { Settings.Addresses.Remove(address); SaveSettings(); }
    }

    public void SetTrusted(string id, bool trusted)
    {
        lock (_lock)
        {
            if (trusted) Settings.Trusted[id] = _peers.TryGetValue(id, out var p) ? p.Name : "Unnamed PC";
            else Settings.Trusted.Remove(id);
            SaveSettings();
        }
    }

    /// <summary>Takes a PC or phone off the list. A PC that is still in use shows up again, but is no longer trusted.</summary>
    public void RemoveDevice(string id)
    {
        if (Phones().Any(p => p.Id == id)) { RemovePhone(id); return; }
        _peers.TryRemove(id, out _);
        SetTrusted(id, false);
    }

    bool IsTrusted(string id) { lock (_lock) return Settings.Trusted.ContainsKey(id); }

    public void UpdateSettings(Action<Settings> change)
    {
        lock (_lock) { change(Settings); SaveSettings(); }
    }

    void SaveSettings()
    {
        try { Settings.Write(SettingsPath, Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Still applies until exit. */ }
    }

    /// <summary>An HTTPS client that proves who we are and only talks to the expected device.</summary>
    HttpClient Client(string? expectedId, Action<string>? onIdentity = null, IPAddress? from = null) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        // Sending from a chosen adapter's own address makes Windows use that adapter.
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (from is not null) socket.Bind(new IPEndPoint(from, 0));
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        },
        SslOptions =
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ClientCertificates = new X509CertificateCollection { _identity.Certificate },
            LocalCertificateSelectionCallback = (_, _, _, _, _) => _identity.Certificate,
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                var id = Identity.IdOf(certificate);
                onIdentity?.Invoke(id);
                return expectedId is null || id == expectedId;
            },
        },
    }) { Timeout = Timeout.InfiniteTimeSpan };

    // ---- Files waiting to be sent ----

    public int Stage(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths)
        {
            if (StagedItem.From(path) is not { Files.Count: > 0 } item) continue;
            lock (_staged)
            {
                _staged.RemoveAll(s => string.Equals(s.Path, item.Path, StringComparison.OrdinalIgnoreCase));
                _staged.Add(item);
            }
            added++;
        }
        return added;
    }

    public void Unstage(string? id) { lock (_staged) _staged.RemoveAll(s => id is null || s.Id == id); }
    internal List<StagedItem> Staged() { lock (_staged) return [.. _staged]; }

    public void SendStaged(IEnumerable<string> peerIds)
    {
        var paths = Staged().Select(s => s.Path).ToList();
        foreach (var id in peerIds.Distinct()) Send(id, paths);
        Unstage(null);
    }

    // ---- Transfers ----

    internal void Track(Transfer t) => _transfers[t.Id] = t;

    public void Cancel(string id)
    {
        if (!_transfers.TryGetValue(id, out var t) || t.Finished) return;
        if (t is Incoming i) EndIncoming(i, TransferState.Cancelled, null);
        else if (t.State == TransferState.Interrupted) { _ = TellCancelled((Outgoing)t); Finish(t, TransferState.Cancelled); }
        else t.Cts.Cancel();
    }

    internal void Finish(Transfer t, TransferState state, string? error = null)
    {
        lock (_lock)
        {
            if (t.Finished) return;
            (t.Error, t.At, t.State) = (error, DateTimeOffset.Now, state);
            SaveHistory();
        }
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            foreach (var t in _transfers.Values.Where(t => t.Finished)) _transfers.TryRemove(t.Id, out _);
            SaveHistory();
        }
    }

    void SaveHistory()
    {
        try
        {
            Settings.Write(HistoryPath, _transfers.Values.Where(t => t.Finished).OrderByDescending(t => t.At).Take(50)
                .Select(HistoryEntry.From).ToList());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public Transfer? Find(string id) => _transfers.GetValueOrDefault(id);
    public bool Busy => _transfers.Values.Any(t => t.State is TransferState.Active or TransferState.Retrying or TransferState.Waiting);

    sealed record HistoryEntry(string Id, string PeerId, string PeerName, bool Incoming, string Title, int FileCount,
        long Total, long Done, TransferState State, string? Error, string? Folder, DateTimeOffset At)
    {
        public static HistoryEntry From(Transfer t) => new(t.Id, t.PeerId, t.PeerName, t.Incoming, t.Title, t.FileCount,
            t.Total, t.DoneBytes, t.State, t.Error, t.Folder, t.At);
        public Transfer ToTransfer() => new()
        {
            Id = Id, PeerId = PeerId, PeerName = PeerName, Incoming = Incoming, Title = Title, FileCount = FileCount,
            Total = Total, DoneBytes = Done, State = State, Error = Error, Folder = Folder, At = At,
        };
    }

    // ---- What the window shows ----

    sealed record RouteView(string Kind, long Speed, bool Tested, string Address, bool Works);

    /// <summary>Phone is "usb", "wifi" (its browser) or "app" (the Ferry app), or null for a PC. Shared changes when a phone lets this PC view other files; 0 means none.</summary>
    sealed record DeviceView(string Id, string Name, bool Online, List<RouteView> Routes, bool Trusted, string Code, string? Phone = null, int Shared = 0, int Waiting = 0);

    public object Snapshot()
    {
        var local = Network.Local();
        Settings s; List<(string Id, string Name)> trusted;
        lock (_lock) { s = Settings; trusted = [.. s.Trusted.Select(t => (t.Key, t.Value))]; }
        string[] saved; lock (_lock) saved = [.. s.Addresses];

        var online = _peers.Values.Select(p => (Peer: p, Routes: p.Routes(local, Preferred))).Where(p => p.Routes.Count > 0).ToList();
        var devices = online.Select(p => new DeviceView(p.Peer.Id, p.Peer.Name, true, p.Routes.Select(r => new RouteView(r.Kind, r.Speed, r.Tested, r.End.Address.ToString(), p.Peer.Works(r)))
                .DistinctBy(r => (r.Kind, r.Works)).ToList(), trusted.Any(t => t.Id == p.Peer.Id), Identity.PairCode(Id, p.Peer.Id))).Concat(trusted.Where(t => online.All(p => p.Peer.Id != t.Id)).Select(t => new DeviceView(t.Id, t.Name, false, [], true, Identity.PairCode(Id, t.Id)))).OrderByDescending(d => d.Online).ThenBy(d => d.Name).ThenBy(d => d.Id).ToList();

        var all = _transfers.Values.ToList();
        return new
        {
            Type = "state",
            Me = new { Name = s.DeviceName, s.SaveFolder, s.Theme, Port, DefaultPort, Addresses = local.Select(a => a.Address.ToString()).Distinct() },
            // Fastest first, matching the order transfers use.
            Ways = local.GroupBy(l => l.Kind).Select(g => (g, Tested: devices.SelectMany(d => d.Routes)
                .Where(r => r.Kind == g.Key && r.Tested).Select(r => r.Speed).DefaultIfEmpty().Max())).Select(w => new
            {
                Kind = w.g.Key, Speed = w.Tested > 0 ? w.Tested : w.g.Max(l => l.Speed), Tested = w.Tested > 0,
                Devices = devices.Count(d => d.Routes.Any(r => r.Kind == w.g.Key && r.Works)),
                Blocked = CableBlocked && w.g.Any(l => Network.IsCableAddress(l.Address)),
            }).OrderByDescending(w => w.Speed),
            Devices = devices.Concat(PhoneDevices()),
            Saved = saved,
            Staged = Staged().Select(i => new { i.Id, i.Name, i.IsFolder, Count = i.Files.Count, i.Size }),
            Requests = all.OfType<Incoming>().Where(t => t.State == TransferState.Waiting).OrderBy(t => t.At)
                .Select(t => new { t.Id, t.PeerName, t.Title, t.FileCount, t.Total, t.Code }),
            Transfers = all.Where(t => t is not Incoming { State: TransferState.Waiting })
                .OrderBy(t => t.Finished).ThenByDescending(t => t.At).Take(60).Select(t => new
                {
                    t.Id, t.PeerId, t.PeerName, t.Incoming, t.Title, t.FileCount, t.Total, Done = Math.Min(t.Total, Interlocked.Read(ref t.DoneBytes)),
                    State = t.State.ToString(), t.Error, t.Via, Speed = t.Speed(), t.Finished, At = t.At.ToUnixTimeMilliseconds(),
                    t.ItemCount, Items = !t.Finished || Watched.Contains(t.Id) ? t.ListItems(200) : null,
                    Files = Watched.Contains(t.Id) && t.FileCount > 1 ? t.ListFiles(60) : null,
                    CanOpen = t.Folder is not null && t.State == TransferState.Done,
                }),
            Share = _share.Describe(local),
            Preferred,
            SpeedTest = DescribeSpeedTest(),
        };
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _discovery.Dispose();
        StopSpeedTest();
        foreach (var t in _transfers.Values.Where(t => !t.Finished)) t.Cts.Cancel();
        await _share.StopAsync();
        if (_server is not null)
        {
            using var quick = new CancellationTokenSource(1000);
            try { await _server.StopAsync(quick.Token); } catch (OperationCanceledException) { }
            await _server.DisposeAsync();
        }
        CleanPartials();
    }
}
