using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Ferry.Core;
using Xunit;

namespace Ferry.Tests;

public sealed class EngineTests : IAsyncLifetime
{
    // Different for each test process, so runs in parallel never discover each other.
    static int _udp = 20000 + Environment.ProcessId % 1000 * 25;
    readonly string _root = Directory.CreateTempSubdirectory("ferry-test-").FullName;
    readonly List<Engine> _engines = [];

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        foreach (var e in _engines) await e.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    async Task<Engine> Start(string name, int? udp = null)
    {
        var e = new Engine(Path.Combine(_root, name), 0, udp ?? Interlocked.Increment(ref _udp));
        e.UpdateSettings(s => { s.DeviceName = name; s.SaveFolder = Path.Combine(_root, name + "-inbox"); });
        await e.StartAsync();
        _engines.Add(e);
        return e;
    }

    string MakeFile(string relative, int size)
    {
        var path = Path.Combine(_root, "src", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    static async Task Until(Func<bool> ready, string what, int seconds = 30)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(25)) if (ready()) return;
        Assert.Fail("Timed out waiting for " + what);
    }

    static string Hash(string path) { using var s = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)); }
    static string Inbox(Engine e, string name) => Path.Combine(e.Settings.SaveFolder, name);
    static TransferState? State(Engine e, string id) => e.Find(id)?.State;
    static JsonElement Snap(Engine e) => JsonSerializer.SerializeToElement(e.Snapshot(), JsonSerializerOptions.Web);

    async Task<(Engine A, Engine B)> Pair(bool trusted = true)
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        Assert.Equal("beta", await a.ConnectAsync("127.0.0.1:" + b.Port));
        if (trusted) b.SetTrusted(a.Id, true);
        return (a, b);
    }

    [Fact]
    public async Task Devices_find_each_other_without_an_address()
    {
        var udp = Interlocked.Increment(ref _udp);
        var (a, b) = (await Start("alpha", udp), await Start("beta", udp));
        await Until(() => Snap(a).GetProperty("devices").GetArrayLength() == 1 && Snap(b).GetProperty("devices").GetArrayLength() == 1, "discovery");
        var (fromA, fromB) = (Snap(a).GetProperty("devices")[0], Snap(b).GetProperty("devices")[0]);
        Assert.Equal("beta", fromA.GetProperty("name").GetString());
        Assert.Equal(fromA.GetProperty("code").GetString(), fromB.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Sends_files_and_folders_intact_without_overwriting()
    {
        var (a, b) = await Pair();
        var big = MakeFile("big.bin", 20_000_000);
        var empty = MakeFile("empty.txt", 0);
        MakeFile("album/one.jpg", 1000);
        MakeFile("album/deep/two.jpg", 300_000);
        var album = Path.Combine(_root, "src", "album");
        for (var round = 0; round < 2; round++)
        {
            var id = a.Send(b.Id, [big, empty, album])!;
            await Until(() => State(a, id) == TransferState.Done && State(b, id) == TransferState.Done, "transfer");
        }
        Assert.Equal(Hash(big), Hash(Inbox(b, "big.bin")));
        Assert.Equal(Hash(big), Hash(Inbox(b, "big (2).bin")));
        Assert.Equal(0, new FileInfo(Inbox(b, "empty.txt")).Length);
        Assert.Equal(Hash(Path.Combine(album, "deep", "two.jpg")), Hash(Inbox(b, "album/deep/two.jpg")));
        Assert.True(File.Exists(Inbox(b, "album (2)/one.jpg")));
    }

    [Fact]
    public async Task Stranger_must_be_accepted_and_can_be_declined()
    {
        var (a, b) = await Pair(trusted: false);
        var file = MakeFile("note.txt", 500);
        var id = a.Send(b.Id, [file])!;
        await Until(() => State(b, id) == TransferState.Waiting, "request");
        Assert.False(File.Exists(Inbox(b, "note.txt")));
        b.Answer(id, false, false);
        await Until(() => State(a, id) == TransferState.Declined, "decline");

        id = a.Send(b.Id, [file])!;
        await Until(() => State(b, id) == TransferState.Waiting, "second request");
        b.Answer(id, true, true);
        await Until(() => State(a, id) == TransferState.Done, "accept");
        Assert.Equal(Hash(file), Hash(Inbox(b, "note.txt")));

        id = a.Send(b.Id, [file])!;
        await Until(() => State(a, id) == TransferState.Done, "trusted send");
    }

    [Fact]
    public async Task Resumes_after_the_connection_drops()
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        using var proxy = new CuttingProxy(b.Port, cutAfter: 12_000_000, cuts: 2);
        await a.ConnectAsync("127.0.0.1:" + proxy.Port);
        b.SetTrusted(a.Id, true);
        var big = MakeFile("big.bin", 40_000_000);
        var id = a.Send(b.Id, [big])!;
        await Until(() => State(a, id) == TransferState.Done && State(b, id) == TransferState.Done, "resumed transfer", 60);
        Assert.Equal(2, proxy.Cut);
        Assert.Equal(Hash(big), Hash(Inbox(b, "big.bin")));
        // Restarting from zero after each cut would have moved over 60 MB.
        Assert.InRange(proxy.Forwarded, 40_000_000, 50_000_000);
    }

    [Fact]
    public async Task Uses_the_fastest_path_and_moves_to_the_next_mid_transfer()
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        b.SetTrusted(a.Id, true);
        using var fast = new CuttingProxy(b.Port, cutAfter: 12_000_000, cuts: 1, ip: "127.0.0.2");
        a.PeerSeen(b.Id, "beta", IPAddress.Loopback, b.Port, 60, speed: 100_000_000);
        a.PeerSeen(b.Id, "beta", IPAddress.Parse("127.0.0.2"), fast.Port, 60, speed: 20_000_000_000);
        a.PeerSeen(b.Id, "beta", IPAddress.Parse("127.0.0.3"), 9, 60, speed: 40_000_000_000); // fastest on paper, but dead
        var big = MakeFile("big.bin", 40_000_000);
        var id = a.Send(b.Id, [big])!;
        await Until(() => State(a, id) == TransferState.Done && State(b, id) == TransferState.Done, "failover");
        Assert.Equal(1, fast.Cut);
        Assert.InRange(fast.Forwarded, 12_000_000, 14_000_000); // the rest went over the slower path
        Assert.Equal(Hash(big), Hash(Inbox(b, "big.bin")));
    }

    [Fact]
    public void A_chosen_connection_goes_first_and_still_falls_back()
    {
        var local = new List<LocalAddress>
        {
            new(IPAddress.Parse("169.254.1.1"), IPAddress.Parse("255.255.0.0"), 8, "Thunderbolt", 20_000_000_000, false),
            new(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("255.255.255.0"), 13, "Wi-Fi", 300_000_000, true),
        };
        var peer = new Peer("x");
        peer.Seen(IPAddress.Parse("169.254.1.2"), 1, 60, 0, 8);
        peer.Seen(IPAddress.Parse("10.0.0.2"), 1, 60, 0, 13);
        string Order(string? chosen) => string.Join(" ", peer.Routes(local, chosen).Select(r => r.Kind));

        Assert.Equal("Thunderbolt Wi-Fi", Order(null));
        Assert.Equal("Wi-Fi Thunderbolt", Order("Wi-Fi"));
        Assert.Equal("Thunderbolt Wi-Fi", Order("Ethernet")); // chosen, but not available
        peer.Failed(peer.Routes(local, "Wi-Fi")[0]);
        Assert.Equal("Thunderbolt Wi-Fi", Order("Wi-Fi"));
        peer.Succeeded(peer.Routes(local).Single(r => r.Kind == "Wi-Fi"));
        peer.Measured(peer.Routes(local).Single(r => r.Kind == "Thunderbolt"), 1_000_000); // a test found it slow
        Assert.Equal("Wi-Fi Thunderbolt", Order(null));
    }

    [Fact]
    public async Task Speed_test_matches_the_real_speed_of_a_connection()
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        using var proxy = new CuttingProxy(b.Port, int.MaxValue, 0, limit: 5_000_000); // 40 Mbps
        a.PeerSeen(b.Id, "beta", IPAddress.Loopback, proxy.Port, 60);
        a.StartSpeedTest([]);
        Assert.True(Snap(a).GetProperty("speedTest").GetProperty("running").GetBoolean());
        await Until(() => !Snap(a).GetProperty("speedTest").GetProperty("running").GetBoolean(), "speed test", 20);
        var row = Snap(a).GetProperty("speedTest").GetProperty("rows")[0];
        Assert.True(row.GetProperty("state").GetString() == "done", $"{row} forwarded {proxy.Forwarded}");
        Assert.InRange(row.GetProperty("speed").GetInt64(), 30_000_000, 50_000_000);
        Assert.True(Snap(a).GetProperty("devices")[0].GetProperty("routes")[0].GetProperty("tested").GetBoolean());
        Assert.False(Directory.Exists(b.Settings.SaveFolder) && Directory.EnumerateFileSystemEntries(b.Settings.SaveFolder).Any());
    }

    [Fact]
    public async Task Shows_each_file_while_it_moves()
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        using var proxy = new CuttingProxy(b.Port, int.MaxValue, 0, slow: true);
        await a.ConnectAsync("127.0.0.1:" + proxy.Port);
        b.SetTrusted(a.Id, true);
        var id = a.Send(b.Id, [MakeFile("1.txt", 10), MakeFile("2.bin", 30_000_000), MakeFile("3.txt", 10), Path.GetDirectoryName(MakeFile("trip/day 1/a.jpg", 20))!])!;
        (a.Watched, b.Watched) = ([id], [id]);
        JsonElement Row(Engine e) => Snap(e).GetProperty("transfers")[0];
        string Files(Engine e) => string.Join(" ", Row(e).GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString() + ":" + f.GetProperty("state").GetString()));
        await Until(() => b.Find(id)?.DoneBytes > 1_000_000, "progress");
        foreach (var e in new[] { a, b })
        {
            Assert.Equal("2.bin:now 3.txt:next day 1/a.jpg:next 1.txt:done", Files(e));
            // Items are what was chosen, in order: a folder counts once, whatever is inside it.
            Assert.Equal("1.txt:False:done 2.bin:False:now 3.txt:False:next day 1:True:next", string.Join(" ", Row(e).GetProperty("items").EnumerateArray()
                .Select(i => $"{i.GetProperty("name").GetString()}:{i.GetProperty("isFolder").GetBoolean()}:{i.GetProperty("state").GetString()}")));
        }
        await Until(() => State(a, id) == TransferState.Done && State(b, id) == TransferState.Done, "transfer");
        Assert.Equal("day 1/a.jpg:done 3.txt:done 2.bin:done 1.txt:done", Files(a));
        a.Watched = [];
        Assert.Equal(JsonValueKind.Null, Row(a).GetProperty("files").ValueKind);
    }

    [Fact]
    public async Task Switching_paths_while_waiting_keeps_the_same_request()
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        using var fast = new CuttingProxy(b.Port, int.MaxValue, 0, ip: "127.0.0.2", holdOpen: true);
        a.PeerSeen(b.Id, "beta", IPAddress.Loopback, b.Port, 60, speed: 1);
        a.PeerSeen(b.Id, "beta", IPAddress.Parse("127.0.0.2"), fast.Port, 60, speed: 2);
        var id = a.Send(b.Id, [MakeFile("note.txt", 500)])!;
        await Until(() => State(b, id) == TransferState.Waiting, "request");
        fast.DropClients(); // the receiver's end stays open, as when a cable is pulled
        await Task.Delay(1500);
        Assert.Equal(1, Snap(b).GetProperty("requests").GetArrayLength());
        b.Answer(id, true, false);
        await Until(() => State(a, id) == TransferState.Done && State(b, id) == TransferState.Done, "answer over the new path");
        Assert.Single(Directory.GetFiles(b.Settings.SaveFolder));
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, "Thunderbolt(TM) Networking", "169.254.1.2", "Thunderbolt")]
    [InlineData(NetworkInterfaceType.Ethernet, "USB4(TM) P2P Network Adapter", "169.254.1.2", "Thunderbolt")]
    [InlineData(NetworkInterfaceType.Ethernet, "Intel(R) Ethernet I225-V", "169.254.1.2", "Direct cable")]
    [InlineData(NetworkInterfaceType.Ethernet, "Intel(R) Ethernet I225-V", "192.168.1.2", "Ethernet")]
    [InlineData(NetworkInterfaceType.Wireless80211, "Microsoft Wi-Fi Direct Virtual Adapter", "192.168.137.1", "Wi-Fi")]
    [InlineData(NetworkInterfaceType.Ethernet, "Hyper-V Virtual Ethernet Adapter", "172.20.0.1", "Virtual network")]
    public void Recognises_connection_types(NetworkInterfaceType type, string description, string ip, string kind) =>
        Assert.Equal(kind, Network.KindOf(type, description, IPAddress.Parse(ip)));

    [Theory, InlineData(true), InlineData(false)]
    public async Task Either_side_can_cancel_and_nothing_is_left_behind(bool sender)
    {
        var (a, b) = (await Start("alpha"), await Start("beta"));
        using var proxy = new CuttingProxy(b.Port, int.MaxValue, 0, slow: true);
        await a.ConnectAsync("127.0.0.1:" + proxy.Port);
        b.SetTrusted(a.Id, true);
        var id = a.Send(b.Id, [MakeFile("big.bin", 60_000_000)])!;
        await Until(() => b.Find(id)?.DoneBytes > 1_000_000, "progress");
        (sender ? a : b).Cancel(id);
        await Until(() => State(a, id) == TransferState.Cancelled && State(b, id) == TransferState.Cancelled, "cancel on both sides");
        await Until(() => Directory.GetFiles(b.Settings.SaveFolder, "*", SearchOption.AllDirectories).Length == 0, "cleanup");
    }

    [Fact]
    public async Task Impostor_at_a_known_address_gets_nothing()
    {
        var (a, c) = (await Start("alpha"), await Start("impostor"));
        // Another device claims this ID at the impostor's address, as a forged announcement would.
        var victim = new string('a', 64);
        a.PeerSeen(victim, "victim", IPAddress.Loopback, c.Port, 60);
        c.SetTrusted(a.Id, true);
        var id = a.Send(victim, [MakeFile("secret.txt", 10)])!;
        await Until(() => State(a, id) == TransferState.Failed, "refusal");
        Assert.Empty(Directory.Exists(c.Settings.SaveFolder) ? Directory.GetFiles(c.Settings.SaveFolder) : []);
    }

    [Fact]
    public async Task Browser_link_downloads_uploads_and_rejects_wrong_codes()
    {
        var a = await Start("alpha");
        var (one, two) = (MakeFile("one.bin", 100_000), MakeFile("naïve file.txt", 50));
        a.Stage([one, two]);
        await a.StartShareAsync();
        var shown = new Uri(Snap(a).GetProperty("share").GetProperty("url").GetString()!);
        var url = $"http://127.0.0.1:{shown.Port}{shown.AbsolutePath}";
        using var http = new HttpClient();

        Assert.Contains("Choose files to send", await http.GetStringAsync(url));
        var list = JsonDocument.Parse(await http.GetStringAsync(url + "/list")).RootElement.GetProperty("files");
        Assert.Equal(File.ReadAllBytes(one), await http.GetByteArrayAsync($"{url}/f/{list[0].GetProperty("id").GetString()}"));
        using (var zip = new ZipArchive(new MemoryStream(await http.GetByteArrayAsync(url + "/all.zip"))))
            Assert.Equal(["naïve file.txt", "one.bin"], zip.Entries.Select(e => e.FullName).Order());

        var sent = RandomNumberGenerator.GetBytes(70_000);
        (await http.PutAsync(url + "/up?name=" + Uri.EscapeDataString("..\\..\\evil.bin"), new ByteArrayContent(sent))).EnsureSuccessStatusCode();
        Assert.Equal(sent, File.ReadAllBytes(Inbox(a, "evil.bin")));

        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{shown.Port}/wrong{i}")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.GetAsync(url)).StatusCode);
        await a.StopShareAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(url));
    }

    [Theory]
    [InlineData("../../evil.exe", "_/_/evil.exe")]
    [InlineData("C:\\Windows\\x.dll", "C_/Windows/x.dll")]
    [InlineData("a/nul.txt", "a/_nul.txt")]
    [InlineData("file.txt:hidden", "file.txt_hidden")]
    [InlineData("name. . ", "name")]
    public void Unsafe_paths_are_neutralised(string raw, string safe) => Assert.Equal(safe, string.Join('/', Names.Segments(raw)));

    /// <summary>Sits between two engines and can cut big connections or slow them down.</summary>
    sealed class CuttingProxy : IDisposable
    {
        readonly TcpListener _listener;
        readonly System.Collections.Concurrent.ConcurrentBag<TcpClient> _clients = [];
        readonly bool _holdOpen;
        readonly int _limit;
        readonly int _target, _cutAfter, _cuts;
        readonly bool _slow;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Cut;
        public long Forwarded;

        public CuttingProxy(int target, int cutAfter, int cuts, bool slow = false, string ip = "127.0.0.1", bool holdOpen = false, int limit = 0)
        {
            (_target, _cutAfter, _cuts, _slow) = (target, cutAfter, cuts, slow);
            _holdOpen = holdOpen;
            _limit = limit;
            _listener = new(IPAddress.Parse(ip), 0);
            _listener.Start();
            _ = Task.Run(async () => { while (true) { var c = await _listener.AcceptTcpClientAsync(); _ = Run(c); } });
        }

        public void DropClients() { _listener.Stop(); foreach (var c in _clients) c.Close(); }

        async Task Run(TcpClient client)
        {
            _clients.Add(client);
            using var server = new TcpClient();
            using (client)
                try
                {
                    await server.ConnectAsync(IPAddress.Loopback, _target);
                    await Task.WhenAny(Pump(client, server, true), Pump(server, client, false));
                }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
            if (_holdOpen) await Task.Delay(20_000);
        }

        async Task Pump(TcpClient from, TcpClient to, bool up)
        {
            var buffer = new byte[65536];
            long total = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int n;
            while ((n = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                await to.GetStream().WriteAsync(buffer.AsMemory(0, n));
                if (!up) continue;
                total += n;
                Interlocked.Add(ref Forwarded, n);
                if (_limit > 0 && (double)total / _limit - clock.Elapsed.TotalSeconds is > 0 and var ahead) await Task.Delay(TimeSpan.FromSeconds(ahead));
                if (_slow && total > 100_000) await Task.Delay(5);
                if (total > _cutAfter && Cut < _cuts) { Interlocked.Increment(ref Cut); return; }
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
