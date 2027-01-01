using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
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

    /// <summary>Scans the code as a phone would and returns its private address.</summary>
    static async Task<string> Scan(Engine e, HttpClient http)
    {
        var shown = new Uri(Snap(e).GetProperty("share").GetProperty("link").GetProperty("url").GetString()!);
        var page = await http.GetStringAsync($"http://127.0.0.1:{shown.Port}{shown.AbsolutePath}");
        return $"http://127.0.0.1:{shown.Port}/{System.Text.RegularExpressions.Regex.Match(page, "\"token\":\"([a-z0-9]+)\"").Groups[1].Value}";
    }

    static string Q(string path) => "p=" + Uri.EscapeDataString(path);
    static async Task<JsonElement> GetJson(HttpClient http, string url) => JsonDocument.Parse(await http.GetStringAsync(url)).RootElement;
    static async Task<JsonElement> PostJson(HttpClient http, string url, object body)
    {
        using var reply = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web)));
        reply.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await reply.Content.ReadAsStringAsync()).RootElement;
    }

    async Task<(Engine E, HttpClient Http, string Url)> Phone()
    {
        var e = await Start("alpha");
        await e.StartShareAsync();
        var http = new HttpClient();
        return (e, http, await Scan(e, http));
    }

    static string PhoneId(Engine e) => e.Settings.Phones[0].Id;

    [Fact]
    public async Task Phone_scans_once_and_stays_connected_after_a_restart()
    {
        var (e, http, url) = await Phone();
        var code = new Uri(Snap(e).GetProperty("share").GetProperty("link").GetProperty("url").GetString()!);
        Assert.Equal("alpha", (await GetJson(http, url + "/state")).GetProperty("deviceName").GetString());
        var phone = Snap(e).GetProperty("share").GetProperty("phones")[0];
        Assert.True(phone.GetProperty("online").GetBoolean());
        Assert.DoesNotContain(url.Split('/')[^1], File.ReadAllText(Path.Combine(_root, "alpha", "settings.json")));

        await e.DisposeAsync();
        _engines.Remove(e);
        var again = await Start("alpha");
        var port = new Uri(Snap(again).GetProperty("share").GetProperty("link").GetProperty("url").GetString()!).Port;
        url = $"http://127.0.0.1:{port}/{url.Split('/')[^1]}";
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(url)).StatusCode);

        again.RemovePhone(phone.GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url + "/state")).StatusCode);
        await again.StopShareAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(url));
    }

    [Fact]
    public async Task Code_works_once_and_guessing_is_stopped()
    {
        var (e, http, url) = await Phone();
        var before = Snap(e).GetProperty("share").GetProperty("link").GetProperty("url").GetString()!;
        var second = await Scan(e, http);
        Assert.NotEqual(url, second);
        Assert.NotEqual(before, Snap(e).GetProperty("share").GetProperty("link").GetProperty("url").GetString());
        // The same device opening the same page twice is one phone, not two.
        var root = url[..url.LastIndexOf('/')];
        (await http.GetAsync(root + new Uri(before).AbsolutePath)).EnsureSuccessStatusCode();
        Assert.Equal(2, e.Settings.Phones.Count);

        for (var i = 0; i < 20; i++) Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{root}/wrong{i}")).StatusCode);
        var fresh = new Uri(Snap(e).GetProperty("share").GetProperty("link").GetProperty("url").GetString()!).AbsolutePath;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.GetAsync(root + fresh)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(url + "/state")).StatusCode); // Phones already connected are unaffected.
    }

    [Fact]
    public async Task Phone_downloads_what_the_PC_sent_it()
    {
        var (e, http, url) = await Phone();
        var (one, trip) = (MakeFile("one.bin", 3_000_000), Path.Combine(_root, "src", "trip"));
        MakeFile("trip/day 1/naïve & file.txt", 50); MakeFile("trip/two.bin", 900);
        e.Stage([MakeFile("not sent.txt", 5)]);
        Assert.NotNull(e.Send(PhoneId(e), [one, trip]));
        Assert.Equal(2, Snap(e).GetProperty("devices")[0].GetProperty("waiting").GetInt32());
        var items = (await GetJson(http, url + "/state")).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!, i => $"{url}/get/{i.GetProperty("id").GetString()}/x");
        Assert.Equal(["one.bin", "trip"], items.Keys.Order());

        Assert.Equal(File.ReadAllBytes(one), await http.GetByteArrayAsync(items["one.bin"]));
        using (var reply = await http.SendAsync(new(HttpMethod.Get, items["one.bin"]) { Headers = { Range = new(1_000_000, 2_499_999) } }))
        {
            Assert.Equal(HttpStatusCode.PartialContent, reply.StatusCode);
            Assert.Equal(File.ReadAllBytes(one)[1_000_000..2_500_000], await reply.Content.ReadAsByteArrayAsync());
        }
        using var open = new FileStream(one, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); // As when it is being edited.
        using (var zip = new ZipArchive(new MemoryStream(await http.GetByteArrayAsync(items["trip"]))))
            Assert.Equal(["trip/day 1/naïve & file.txt", "trip/two.bin"], zip.Entries.Select(x => x.FullName).Order());
        using (var zip = new ZipArchive(new MemoryStream(await http.GetByteArrayAsync(url + "/all/x.zip"))))
            Assert.Equal(["one.bin", "trip/day 1/naïve & file.txt", "trip/two.bin"], zip.Entries.Select(x => x.FullName).Order());
        await Until(() => Snap(e).GetProperty("devices")[0].GetProperty("waiting").GetInt32() == 0, "items to count as downloaded");
    }

    [Fact]
    public async Task PC_views_and_copies_files_the_phone_shares()
    {
        var (e, http, url) = await Phone();
        var id = PhoneId(e);
        var when = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero).ToUnixTimeMilliseconds();
        byte[] a = RandomNumberGenerator.GetBytes(40_000), b = RandomNumberGenerator.GetBytes(90);
        var batch = (await PostJson(http, url + "/share", new object[] { new { path = "DCIM/Camera/a.jpg", size = a.Length, changed = when },
            new { path = "DCIM/Camera/b.jpg", size = b.Length, changed = when }, new { path = "DCIM/../../c.jpg", size = 1, changed = 0 } })).GetProperty("batch").GetInt32();
        await PostJson(http, url + "/share", new[] { new { path = "image.jpg", size = 1, changed = 1 }, new { path = "image.jpg", size = 2, changed = 2 } });

        Assert.Equal(["DCIM", "image (2).jpg", "image.jpg"], e.ListPhone(id, "").Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["Camera", "_"], e.ListPhone(id, "DCIM").Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal(40_090, e.ListPhone(id, "DCIM").Single(x => x.Name == "Camera").Size);

        e.CopyFromPhone(id, [.. e.ListPhone(id, "DCIM").Where(x => x.Name == "Camera")]);
        var wanted = (await GetJson(http, url + "/state")).GetProperty("wanted")[0].GetString();
        var list = await GetJson(http, $"{url}/want/{wanted}");
        Assert.Equal(2, list.GetArrayLength());
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(batch, list[i][0].GetInt32());
            (await http.PutAsync($"{url}/up/{wanted}/{i}?offset=0", new ByteArrayContent(list[i][1].GetInt32() == 0 ? a : b))).EnsureSuccessStatusCode();
        }
        Assert.Equal(TransferState.Done, State(e, wanted!));
        Assert.Equal(a, File.ReadAllBytes(Inbox(e, "Camera/a.jpg")));
        Assert.Equal(2024, File.GetLastWriteTimeUtc(Inbox(e, "Camera/a.jpg")).Year);

        // Reloading the page loses the phone's side, so nothing is offered any more.
        e.CopyFromPhone(id, [.. e.ListPhone(id, "")]);
        (await http.GetAsync(url)).EnsureSuccessStatusCode();
        Assert.Empty(e.ListPhone(id, ""));
        Assert.Equal("Failed", Snap(e).GetProperty("transfers")[0].GetProperty("state").GetString());
        Assert.Throws<IOException>(() => e.CopyFromPhone(id, [new("DCIM", "DCIM", true, 0, 0)]));
    }

    [Fact]
    public async Task Phone_sends_a_folder_and_resumes_a_cut_file()
    {
        var (e, http, url) = await Phone();
        byte[] big = RandomNumberGenerator.GetBytes(5_000_000), small = RandomNumberGenerator.GetBytes(900);
        var id = (await PostJson(http, url + "/up", new[] { new WireFile("DCIM/a.jpg", big.Length), new WireFile("DCIM/more/a.jpg", small.Length), new WireFile("..\\..\\evil.bin", 0) })).GetProperty("id").GetString();

        // Promise the whole file, then hang up part way.
        using (var tcp = new TcpClient("127.0.0.1", new Uri(url).Port))
        {
            await tcp.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes($"PUT /{url.Split('/')[^1]}/up/{id}/0?offset=0 HTTP/1.1\r\nHost: x\r\nContent-Length: {big.Length}\r\n\r\n"));
            await tcp.GetStream().WriteAsync(big.AsMemory(0, 2_000_000));
            await Until(() => Snap(e).GetProperty("transfers")[0].GetProperty("done").GetInt64() > 1_000_000, "first part");
        }
        var offset = (await GetJson(http, $"{url}/up/{id}/0")).GetProperty("offset").GetInt32();
        Assert.InRange(offset, 1_000_000, 2_000_000);
        await Task.WhenAll(
            http.PutAsync($"{url}/up/{id}/0?offset={offset}", new ByteArrayContent(big[offset..])),
            http.PutAsync($"{url}/up/{id}/1?offset=0", new ByteArrayContent(small)),
            http.PutAsync($"{url}/up/{id}/2?offset=0", new ByteArrayContent([])));
        Assert.Equal(TransferState.Done, State(e, id!));
        Assert.Equal(big, File.ReadAllBytes(Inbox(e, "DCIM/a.jpg")));
        Assert.Equal(small, File.ReadAllBytes(Inbox(e, "DCIM/more/a.jpg")));
        Assert.True(File.Exists(Inbox(e, "_/_/evil.bin")));
        Assert.Contains("ZoneId=3", File.ReadAllText(Inbox(e, "DCIM/a.jpg") + ":Zone.Identifier"));
    }

    [Fact]
    public async Task Phone_cannot_delete_replace_or_look_around()
    {
        var (e, http, url) = await Phone();
        var (file, secret) = (MakeFile("keep/file.txt", 500), MakeFile("keep/secret.txt", 500));
        var before = Hash(file);
        e.Stage([secret]);
        e.Send(PhoneId(e), [file]);
        var get = $"/get/{(await GetJson(http, url + "/state")).GetProperty("items")[0].GetProperty("id").GetString()}/file.txt";
        foreach (var method in new[] { "DELETE", "PUT", "PATCH", "POST", "MOVE" })
            foreach (var at in new[] { get, "", "/state", "/all/x.zip" })
                Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(new(new(method), url + at))).StatusCode);

        // It can only ask for what was sent to it, never by name or folder.
        foreach (var at in new[] { "/list?p=C%3A%5C", "/file/x?p=" + Uri.EscapeDataString(secret), "/get/" + Uri.EscapeDataString(secret) + "/x", "/get/..%2F..%2Fsecret.txt/x" })
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url + at)).StatusCode);
        Assert.DoesNotContain("secret", await http.GetStringAsync(url + "/state"));
        // Nor can another phone see it.
        var other = await Scan(e, http);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(other + get)).StatusCode);

        // Sending a name that exists keeps both.
        for (var i = 0; i < 2; i++)
        {
            var id = (await PostJson(http, url + "/up", new[] { new WireFile("same.txt", 1) })).GetProperty("id").GetString();
            (await http.PutAsync($"{url}/up/{id}/0?offset=0", new ByteArrayContent([(byte)('a' + i)]))).EnsureSuccessStatusCode();
        }
        Assert.Equal("a", File.ReadAllText(Inbox(e, "same.txt")));
        Assert.Equal("b", File.ReadAllText(Inbox(e, "same (2).txt")));
        Assert.Equal(before, Hash(file));
    }

    [Fact]
    public async Task Old_devices_can_be_removed_for_good()
    {
        var (e, _, _) = await Phone();
        var (gone, kept) = (new string('a', 64), new string('b', 64));
        e.SetTrusted(gone, true); e.SetTrusted(kept, true);
        Assert.Equal(3, Snap(e).GetProperty("devices").GetArrayLength());
        e.RemoveDevice(gone);
        e.RemoveDevice(PhoneId(e));
        Assert.Equal([kept], Snap(e).GetProperty("devices").EnumerateArray().Select(d => d.GetProperty("id").GetString()));
        await e.DisposeAsync();
        _engines.Remove(e);
        var again = await Start("alpha");
        Assert.Equal([kept], again.Settings.Trusted.Keys);
        Assert.Empty(again.Settings.Phones);
    }

    // ---- The Android app, played here by an HTTPS client. ----

    static HttpClient AppHttp(string key) => new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, c, _, _) => Identity.IdOf(c!) == key });

    async Task<(Engine E, HttpClient Http, string Url, string Id)> App()
    {
        var (e, web, page) = await Phone();
        var link = await PostJson(web, page + "/app", new { });
        var http = AppHttp(link.GetProperty("key").GetString()!);
        var root = $"https://127.0.0.1:{link.GetProperty("port").GetInt32()}";
        var pair = new { code = link.GetProperty("code").GetString(), name = "Pixel 9" };
        var token = (await PostJson(http, root + "/pair", pair)).GetProperty("token").GetString();
        // The code is used up, the app replaces the page, and its address is refused without encryption.
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync(root + "/pair", pair)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync(page + "/state")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync(page[..page.LastIndexOf('/')] + "/" + token + "/state")).StatusCode);
        Assert.Equal(["Pixel 9"], e.Settings.Phones.Select(p => p.Name));
        return (e, http, root + "/" + token, PhoneId(e));
    }

    /// <summary>Answers one question from the PC the way the app does.</summary>
    static async Task<JsonElement> Reply(HttpClient http, string url, object answer)
    {
        for (var v = 0; ;)
        {
            var next = await GetJson(http, $"{url}/next?v={v}");
            v = next.GetProperty("version").GetInt32();
            if (next.GetProperty("asks").EnumerateArray().FirstOrDefault() is not { ValueKind: JsonValueKind.Object } ask) continue;
            (await http.PostAsJsonAsync($"{url}/reply/{ask.GetProperty("id").GetInt32()}", answer)).EnsureSuccessStatusCode();
            return ask;
        }
    }

    [Fact]
    public async Task App_phone_shows_folders_and_sends_files()
    {
        var (e, http, url, id) = await App();
        Assert.Equal("app", Snap(e).GetProperty("devices")[0].GetProperty("phone").GetString());
        var listing = Task.Run(() => e.ListPhone(id, "/sdcard/Download"));
        var asked = await Reply(http, url, new { items = new[] { new { name = "a.pdf", path = "/sdcard/Download/a.pdf", folder = false, size = 3, changed = 1 } } });
        Assert.Equal(("list", "/sdcard/Download"), (asked.GetProperty("kind").GetString(), asked.GetProperty("paths")[0].GetString()));
        Assert.Equal("a.pdf", (await listing).Single().Name);
        var refused = Task.Run(() => e.ListPhone(id, ""));
        await Reply(http, url, new { error = "File access is off." });
        Assert.Equal("File access is off.", (await Assert.ThrowsAsync<IOException>(() => refused)).Message);

        var data = RandomNumberGenerator.GetBytes(300_000);
        var copy = Task.Run(() => e.CopyFromPhone(id, [new("Download", "/sdcard/Download", true, 0, 0)]));
        await Reply(http, url, new { files = new[] { new { path = "/sdcard/Download/x/a.bin", relative = "Download/x/a.bin", size = data.Length, changed = 1715000000000 } } });
        await copy;
        var job = (await GetJson(http, url + "/next?v=0")).GetProperty("send")[0].GetProperty("id").GetString()!;
        Assert.Equal("/sdcard/Download/x/a.bin", (await GetJson(http, $"{url}/want/{job}"))[0].GetString());
        (await http.PutAsync($"{url}/up/{job}/0?offset=0", new ByteArrayContent(data))).EnsureSuccessStatusCode();
        Assert.Equal(data, File.ReadAllBytes(Inbox(e, "Download/x/a.bin")));
        Assert.Equal(TransferState.Done, State(e, job));

        // Names that try to leave the save folder stay inside it.
        copy = Task.Run(() => e.CopyFromPhone(id, [new("x", "/x", false, 1, 0)]));
        await Reply(http, url, new { files = new[] { new { path = "/x", relative = "../../evil.txt", size = 1, changed = 0 } } });
        await copy;
        job = (await GetJson(http, url + "/next?v=0")).GetProperty("send")[0].GetProperty("id").GetString()!;
        (await http.PutAsync($"{url}/up/{job}/0?offset=0", new ByteArrayContent([1]))).EnsureSuccessStatusCode();
        Assert.Empty(Directory.GetFiles(_root, "evil.txt", SearchOption.TopDirectoryOnly));

        e.RemovePhone(id);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url + "/next?v=0")).StatusCode);
    }

    [Fact]
    public async Task App_phone_gets_only_what_was_sent_to_it()
    {
        var (e, http, url, id) = await App();
        var (one, secret) = (MakeFile("trip/one.bin", 900_000), MakeFile("secret.txt", 9));
        e.Stage([secret]);
        // The open request is answered at once when there is something to fetch.
        var v = (await GetJson(http, url + "/next?v=0")).GetProperty("version").GetInt32();
        var waiting = GetJson(http, $"{url}/next?v={v}");
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        var job = e.Send(id, [Path.GetDirectoryName(one)!])!;
        Assert.Equal(job, (await waiting.WaitAsync(TimeSpan.FromSeconds(3))).GetProperty("receive")[0].GetProperty("id").GetString());
        Assert.Equal("trip/one.bin", (await GetJson(http, $"{url}/down/{job}"))[0].GetProperty("path").GetString());
        Assert.Equal(File.ReadAllBytes(one), await http.GetByteArrayAsync($"{url}/down/{job}/0?offset=0"));
        Assert.Equal(File.ReadAllBytes(one)[500_000..], await http.GetByteArrayAsync($"{url}/down/{job}/0?offset=500000"));
        Assert.Equal(900_000, e.Find(job)!.DoneBytes);
        foreach (var at in new[] { $"/down/{job}/1?offset=0", $"/down/{job}/-1?offset=0", "/down/x", "/down/" + Uri.EscapeDataString(secret) }) Assert.Equal(HttpStatusCode.Gone, (await http.GetAsync(url + at)).StatusCode);
        foreach (var method in new[] { "DELETE", "PATCH", "PUT" }) Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(new(new(method), $"{url}/down/{job}/0"))).StatusCode);
        (await http.PostAsync($"{url}/done/{job}", null)).EnsureSuccessStatusCode();
        Assert.Equal(TransferState.Done, State(e, job));
        Assert.Equal(HttpStatusCode.Gone, (await http.GetAsync($"{url}/down/{job}/0?offset=0")).StatusCode);

        var second = e.Send(id, [one])!;
        e.Cancel(second);
        Assert.Equal(TransferState.Cancelled, State(e, second));
        (await http.PostAsync(url + "/bye", null)).EnsureSuccessStatusCode();
        Assert.False(Snap(e).GetProperty("devices")[0].GetProperty("online").GetBoolean());
        Assert.Throws<IOException>(() => e.ListPhone(id, ""));
    }

    // ---- Phones on a USB cable. The code that reads phones works on any folder Windows can show, so an ordinary one stands in. ----

    [Fact]
    public void Cable_lists_reads_and_adds_without_replacing()
    {
        var cable = new Ferry.App.Cable();
        var (a, zip) = (MakeFile("phone/DCIM/a.jpg", 3_000_000), MakeFile("phone/DCIM/b.zip", 10));
        MakeFile("phone/DCIM/Camera/c.jpg", 5); MakeFile("phone/no ending", 0);
        File.SetLastWriteTimeUtc(a, new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc));
        var root = Path.Combine(_root, "src", "phone");
        Assert.Equal(["DCIM", "no ending"], cable.List(root).Select(i => i.Name).Order(StringComparer.Ordinal));
        var items = cable.List(Path.Combine(root, "DCIM")).ToDictionary(i => i.Name);
        Assert.Equal(["Camera", "a.jpg", "b.zip"], items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((true, false, false), (items["Camera"].Folder, items["a.jpg"].Folder, items["b.zip"].Folder));
        Assert.Equal(3_000_000, items["a.jpg"].Size);
        Assert.Equal(2024, DateTimeOffset.FromUnixTimeMilliseconds(items["a.jpg"].Changed).Year);
        var read = new MemoryStream();
        cable.Read(items["a.jpg"].Path, read, default);
        Assert.Equal(File.ReadAllBytes(a), read.ToArray());
        Assert.Throws<IOException>(() => cable.List(Path.Combine(root, "gone")));

        var target = Path.Combine(_root, "src", "Download");
        Directory.CreateDirectory(target);
        double seen = 0;
        for (var i = 0; i < 2; i++) Ferry.App.Cable.SendInto(target, [a, Path.Combine(root, "DCIM")], p => seen = p, default);
        Assert.Equal(1, seen);
        Assert.Equal(Hash(a), Hash(Path.Combine(target, "Ferry", "a.jpg")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(target, "Ferry")).Length);
        Assert.True(File.Exists(Path.Combine(target, "Ferry", "DCIM", "Camera", "c.jpg")));
        Assert.True(File.Exists(zip));
        Assert.Empty(cable.Phones()); // No phone is plugged in while tests run.
    }

    /// <summary>A phone made from a folder, whose cable can be pulled.</summary>
    sealed class FakePhone(string root) : ICable
    {
        readonly Ferry.App.Cable _real = new();
        public Func<string, int, Stream, Stream> Wrap = (_, _, s) => s;
        public int Reads;
        public List<(string, string)> Phones() => [(root, "Pixel")];
        public List<PhoneEntry> List(string path) => _real.List(path);
        public void Read(string path, Stream output, CancellationToken ct) => _real.Read(path, Wrap(path, ++Reads, output), ct);
        public void Send(string phone, IReadOnlyList<string> paths, Action<double> progress, CancellationToken ct) => Ferry.App.Cable.SendInto(root, paths, progress, ct);
    }

    sealed class Short(Stream inner, long keep) : MemoryStream { public override void Write(byte[] b, int o, int n) { n = (int)Math.Min(n, keep); keep -= n; if (n > 0) inner.Write(b, o, n); } }
    sealed class Pulled : MemoryStream { public override void Write(byte[] b, int o, int n) => throw new System.Runtime.InteropServices.COMException("gone"); }

    [Fact]
    public async Task Cable_phone_copies_both_ways_and_survives_trouble()
    {
        var e = await Start("alpha");
        var (a, c) = (MakeFile("phone/DCIM/a.jpg", 2_500_000), MakeFile("phone/DCIM/Camera/c.jpg", 700));
        var root = Path.Combine(_root, "src", "phone");
        var phone = new FakePhone(root);
        e.Cable = phone;
        e.FindPlugged();
        var device = Snap(e).GetProperty("devices")[0];
        Assert.Equal(("Pixel", "usb", true), (device.GetProperty("name").GetString(), device.GetProperty("phone").GetString(), device.GetProperty("online").GetBoolean()));
        string Last() => Snap(e).GetProperty("transfers")[0].GetProperty("state").GetString()!;
        async Task Copy() { var n = Snap(e).GetProperty("transfers").GetArrayLength(); e.CopyFromPhone(root, e.ListPhone(root, "")); await Until(() => Snap(e).GetProperty("transfers").GetArrayLength() > n && Last() is "Done" or "Failed", "copy"); }

        // One bad read is noticed and repeated.
        phone.Wrap = (p, n, s) => n == 1 ? new Short(s, 400) : s;
        await Copy();
        Assert.Equal("Done", Last());
        Assert.Equal((Hash(a), Hash(c)), (Hash(Inbox(e, "DCIM/a.jpg")), Hash(Inbox(e, "DCIM/Camera/c.jpg"))));

        phone.Wrap = (_, _, _) => new Pulled();
        await Copy();
        Assert.Equal("Failed", Last());
        Assert.False(Directory.Exists(Inbox(e, "DCIM (2)/Camera")) && Directory.GetFiles(Inbox(e, "DCIM (2)/Camera")).Length > 0);

        var id = e.Send(root, [MakeFile("to phone.txt", 1234)])!;
        await Until(() => State(e, id) == TransferState.Done, "send over USB");
        Assert.Equal(1234, new FileInfo(Path.Combine(root, "Ferry", "to phone.txt")).Length);
        e.Cable = null;
        e.FindPlugged();
        Assert.Empty(Snap(e).GetProperty("devices").EnumerateArray());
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
