using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using QRCoder;

namespace Ferry.Core;

/// <summary>
/// The phone link: a web page for devices without Ferry. The QR code holds a short code that works for one device.
/// Opening it gives that device a long private address of its own, which keeps working until it is removed here.
/// A phone gets only the files sent to it from this PC, and can't see anything else here. This PC can view and copy
/// the files chosen on the phone. Neither side can delete or change the other's files.
/// </summary>
sealed partial class ShareServer(Engine engine)
{
    const int PreferredPort = 48621, MaxMisses = 20, MaxPhones = 30, CodeLength = 8, TokenLength = 28, Lanes = 4;
    const int Block = 1 << 20, OnlineFor = 8_000, GiveUpAfter = 10 * 60_000;
    // Capital letters and digits only: QR codes pack these tighter, so the squares are bigger and scan faster.
    const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    static readonly string Page = Read("share.html");
    static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    readonly ConcurrentDictionary<IPAddress, int> _misses = new();
    readonly ConcurrentDictionary<string, long> _seen = new();
    /// <summary>By phone: what it lets this PC view, and what was sent to it.</summary>
    readonly ConcurrentDictionary<string, SharedFiles> _shared = new();
    readonly ConcurrentDictionary<string, List<Offered>> _offers = new();
    /// <summary>By transfer: the files this PC asked a phone for, as positions in the phone's own lists.</summary>
    readonly ConcurrentDictionary<string, int[][]> _wanted = new();
    readonly ConcurrentDictionary<string, (string Path, int Size)> _qr = new();
    readonly SemaphoreSlim _gate = new(1);
    readonly Lock _lock = new();
    WebApplication? _app;
    CancellationTokenSource _stop = new();
    string _code = "";
    /// <summary>The last code used. Browsers sometimes open a page twice, so the same device may repeat it for a minute.</summary>
    (string Code, string Token, IPAddress Ip, long Until) _used = ("", "", IPAddress.None, 0);
    int _port;

    sealed class Offered(StagedItem item) { public StagedItem Item { get; } = item; public bool Taken; }

    public bool Running => _app is not null;

    static string Read(string name)
    {
        using var reader = new StreamReader(typeof(ShareServer).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (Running) return;
            _misses.Clear();
            _stop = new();
            NewCode();
            var app = await engine.Listen(PreferredPort, Handle, secure: false);
            _port = Engine.PortOf(app);
            _appServer = await engine.Listen(AppPort, HandleApp, secure: true, anyone: true);
            _appPort = Engine.PortOf(_appServer);
            _app = app;
            _ = WarmUp(_port);
            _ = Tidy(_stop.Token);
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_app is not { } app) return;
            _app = null;
            _stop.Cancel();
            foreach (var t in engine.PhoneUploads()) engine.EndIncoming(t, TransferState.Failed, "The phone link was turned off.");
            using var quick = new CancellationTokenSource(500);
            try { await app.StopAsync(quick.Token); } catch (OperationCanceledException) { }
            await app.DisposeAsync();
            if (_appServer is { } other)
            {
                _appServer = null;
                using var quick2 = new CancellationTokenSource(500);
                try { await other.StopAsync(quick2.Token); } catch (OperationCanceledException) { }
                await other.DisposeAsync();
            }
        }
        finally { _gate.Release(); }
    }

    void NewCode() => _code = RandomNumberGenerator.GetString(Letters, CodeLength);

    /// <summary>The first page of a session is slow while .NET compiles the code for it. Do that now, before anyone scans.</summary>
    async Task WarmUp(int port)
    {
        try
        {
            _ = Render(new Phone { Name = "" }, "");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var _r = await http.GetAsync($"http://127.0.0.1:{port}/", _stop.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Ends uploads whose phone left and never came back.</summary>
    async Task Tidy(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(30_000, stop);
                foreach (var t in engine.PhoneUploads().Where(t => Environment.TickCount64 - t.Touched > GiveUpAfter))
                    engine.EndIncoming(t, TransferState.Failed, "The phone left before everything arrived.");
                foreach (var t in engine.PhoneFetches().Where(t => Environment.TickCount64 - t.Touched > GiveUpAfter))
                    engine.Finish(t, TransferState.Failed, "The phone left before it had everything.");
                foreach (var id in _paths.Keys.Where(id => engine.Find(id) is not { Finished: false })) _paths.TryRemove(id, out _);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---- What the window shows ----

    public object Describe(List<LocalAddress> local) => new
    {
        On = Running,
        Link = Running && MainAddress(local) is { } a ? LinkTo(a) : null,
        Phones = engine.Phones().OrderByDescending(p => p.Seen).Select(p => new { p.Id, p.Name, Online = Online(p.Id) }),
    };

    object LinkTo(LocalAddress a)
    {
            var url = $"HTTP://{a.Address}:{_port}/{_code}";
            if (_qr.Count > 20) _qr.Clear();
            var (path, size) = _qr.GetOrAdd(url, MakeQr);
            return new { Url = url.Replace("HTTP", "http"), Qr = path, QrSize = size };
    }

    public bool Online(string id) => Running && _seen.TryGetValue(id, out var at) && Environment.TickCount64 - at < (engine.IsApp(id) ? AppOnlineFor : OnlineFor);

    static LocalAddress? MainAddress(List<LocalAddress> local) =>
        local.Where(a => a.Kind is not ("Virtual network" or "Bluetooth")).OrderBy(a => Network.IsCableAddress(a.Address)).FirstOrDefault() ?? local.FirstOrDefault();

    // ---- Files between this PC and a phone ----

    public int SharedVersion(string phone) => _shared.TryGetValue(phone, out var s) ? s.Version : 0;
    public List<PhoneEntry> ListShared(string phone, string path) => _shared.TryGetValue(phone, out var s) ? s.List(path) : [];
    List<Offered> Offers(string phone) { lock (_lock) return [.. _offers.GetValueOrDefault(phone, [])]; }
    public int Waiting(string phone) => Offers(phone).Count(o => !o.Taken);

    public void Offer(string phone, List<StagedItem> items)
    {
        lock (_lock) _offers[phone] = [.. items.Select(i => new Offered(i)).Concat(_offers.GetValueOrDefault(phone, []).Where(o => items.All(i => i.Path != o.Item.Path))).Take(50)];
    }

    /// <summary>Asks the phone's page for files it has shared. It picks the request up within a second and sends them.</summary>
    public void Fetch(string phone, string name, IReadOnlyList<string> paths)
    {
        var files = _shared.TryGetValue(phone, out var shared) ? shared.Resolve(paths) : [];
        if (files.Count == 0) throw new IOException("Those files are no longer available. Choose the folder on the phone again.");
        var t = Engine.NewFromPhone(phone, name, [.. files.Select(f => new WireFile(f.Relative, f.Size))], [.. files.Select(f => f.Changed)], browser: true, Lanes);
        t.Via = "Wi-Fi";
        if (engine.Begin(t) is null) _wanted[t.Id] = [.. files.Select(f => new[] { f.Batch, f.Index })];
    }

    /// <summary>A freshly opened page no longer has the files chosen on the one before it.</summary>
    void Forget(string phone)
    {
        _shared.TryRemove(phone, out _);
        foreach (var t in engine.PhoneUploads().Where(t => t.PeerId == phone)) engine.EndIncoming(t, TransferState.Failed, "The page on the phone was closed or reloaded.");
        foreach (var id in _wanted.Keys.Where(id => engine.Find(id) is not { Finished: false })) _wanted.TryRemove(id, out _);
    }

    /// <summary>The QR code as an SVG path, one unit per module, with its quiet border included.</summary>
    static (string, int) MakeQr(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        var path = new StringBuilder();
        for (var y = 0; y < rows.Count; y++)
            for (var x = 0; x < rows.Count; x++)
                if (rows[y][x]) path.Append($"M{x} {y}h1v1h-1z");
        return (path.ToString(), rows.Count);
    }

    // ---- Who is asking ----

    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Swaps the code on screen for a private address. The code stops working for everyone else.</summary>
    string? Redeem(string code, IPAddress ip, string agent)
    {
        lock (_lock)
        {
            var given = Encoding.UTF8.GetBytes(code.ToUpperInvariant());
            bool Is(string known) => CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(known));
            if (Is(_used.Code) && ip.Equals(_used.Ip) && Environment.TickCount64 < _used.Until) return _used.Token;
            if (!Is(_code)) return null;
            var token = RandomNumberGenerator.GetString(Letters.ToLowerInvariant(), TokenLength);
            engine.AddPhone(new Phone { Id = Guid.NewGuid().ToString("N"), Name = NameFor(agent), Key = Hash(token), Seen = DateTimeOffset.Now }, MaxPhones);
            _used = (_code, token, ip, Environment.TickCount64 + 60_000);
            NewCode();
            return token;
        }
    }

    string NameFor(string agent)
    {
        bool Has(string word) => agent.Contains(word, StringComparison.OrdinalIgnoreCase);
        var name = Has("iPhone") ? "iPhone" : Has("iPad") ? "iPad" : Has("Android") ? Has("Mobile") ? "Android phone" : "Android tablet"
            : Has("Windows") ? "Windows PC" : Has("Mac OS") ? "Mac or iPad" : Has("Linux") ? "Linux PC" : "Browser";
        var taken = engine.Phones().Select(p => p.Name).ToHashSet();
        var free = name;
        for (var n = 2; taken.Contains(free); n++) free = $"{name} {n}";
        return free;
    }

    async Task Handle(HttpContext c)
    {
        var ip = (c.Connection.RemoteIpAddress ?? IPAddress.None).MapToIPv4();
        var path = (c.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        var headers = c.Response.Headers;
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers.CacheControl = "no-store";
        if (path.Length == 0) { c.Response.StatusCode = 404; return; }

        try
        {
            if (path[0].Length == TokenLength)
            {
                var key = Hash(path[0]);
                if (engine.Phones().FirstOrDefault(p => !p.App && p.Key == key) is not { } phone) { await Gone(c); return; }
                _seen[phone.Id] = Environment.TickCount64;
                phone.Seen = DateTimeOffset.Now;
                await Serve(c, phone, path[0], path[1..]);
                return;
            }
            if (_misses.GetValueOrDefault(ip) >= MaxMisses) { c.Response.StatusCode = 429; return; }
            if (c.Request.Method == "GET" && path.Length == 1 && Redeem(path[0], ip, c.Request.Headers.UserAgent.ToString()) is { } token)
            {
                var key = Hash(token);
                // The page comes back at once, with no redirect, and then changes its own address to the private one.
                if (engine.Phones().FirstOrDefault(p => p.Key == key) is { } added) { _seen[added.Id] = Environment.TickCount64; await SendPage(c, added, token); return; }
            }
            if (path is not ["favicon.ico"]) _misses.AddOrUpdate(ip, 1, (_, n) => n + 1);
            await Gone(c);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            if (!c.Response.HasStarted) c.Response.StatusCode = (e as BadHttpRequestException)?.StatusCode ?? 400;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            if (c.Response.HasStarted || c.RequestAborted.IsCancellationRequested) c.Abort(); else c.Response.StatusCode = 500;
        }
    }

    static async Task Gone(HttpContext c)
    {
        c.Response.StatusCode = 404;
        c.Response.ContentType = "text/html; charset=utf-8";
        await c.Response.WriteAsync("""<!DOCTYPE html><meta name="viewport" content="width=device-width"><meta name="color-scheme" content="light dark"><title>Ferry</title><body style="font:17px/1.5 system-ui;margin:15vh 28px"><h1 style="font-size:26px">Scan the code again</h1><p>This page isn't connected any more. In Ferry on the PC, open Phone link and scan the code shown there.<p>Using the Ferry app? Carry on there. You can close this page.""");
    }

    async Task Serve(HttpContext c, Phone phone, string token, string[] path)
    {
        switch (c.Request.Method, path)
        {
            case ("GET", []): await SendPage(c, phone, token); break;
            case ("GET", ["Ferry.apk"]): await SendApk(c); break;
            case ("POST", ["app"]): await c.Response.WriteAsJsonAsync(NewAppCode(phone), Json); break;
            case ("GET", ["state"]): await c.Response.WriteAsJsonAsync(State(phone), Json); break;
            case ("GET", ["get", var id, _]):
                if (Offers(phone.Id).FirstOrDefault(o => o.Item.Id == id) is not { } offer) { await Gone(c); break; }
                if (offer.Item.IsFolder) await SendZip(c, phone, [offer]); else await SendFile(c, phone, offer);
                break;
            case ("GET", ["all", _]): await SendZip(c, phone, Offers(phone.Id)); break;
            case ("POST", ["share"]):
                c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 100 << 20;
                var items = await Engine.ReadJson<SharedFiles.Item[]>(c);
                if (items.Any(i => i is null) || !Engine.Sensible([.. items.Select(i => new WireFile(i.Path, i.Size))])) { c.Response.StatusCode = 400; break; }
                await c.Response.WriteAsJsonAsync(new { Batch = _shared.GetOrAdd(phone.Id, _ => new()).Add(items) }, Json);
                break;
            case ("POST", ["unshare"]): _shared.TryRemove(phone.Id, out _); break;
            case ("GET", ["want", var id]):
                if (engine.Find(id)?.PeerId == phone.Id && _wanted.TryGetValue(id, out var wanted)) await c.Response.WriteAsJsonAsync(wanted, Json);
                else c.Response.StatusCode = 404;
                break;
            case ("POST", ["up"]): await StartUpload(c, phone); break;
            case ("GET", ["up", var id, var index]): await UploadOffset(c, phone, id, index); break;
            case ("PUT", ["up", var id, var index]) when int.TryParse(index, out var i): await engine.HandleFile(c, phone.Id, id, i, hashed: false); break;
            case ("POST", ["stop", var id]): if (engine.Find(id) is { } t && t.PeerId == phone.Id) engine.Cancel(id); break;
            default: c.Response.StatusCode = 404; break;
        }
    }

    // ---- The page ----

    object State(Phone phone) => new
    {
        engine.Settings.DeviceName,
        App = Apk is not null,
        SaveFolder = Path.GetFileName(Path.TrimEndingDirectorySeparator(engine.Settings.SaveFolder)),
        Items = Offers(phone.Id).Select(o => new { o.Item.Id, o.Item.Name, Folder = o.Item.IsFolder, o.Item.Files.Count, o.Item.Size, o.Taken }),
        Wanted = engine.PhoneUploads().Where(t => t.PeerId == phone.Id && _wanted.ContainsKey(t.Id)).Select(t => t.Id),
        Moves = engine.TransfersOf(phone.Id).Where(t => !t.Finished || DateTimeOffset.Now - t.At < TimeSpan.FromSeconds(20))
            .OrderByDescending(t => t.At).Take(20)
            .Select(t => new { t.Id, t.Title, ToPc = t.Incoming, t.Total, Done = Math.Min(t.Total, Interlocked.Read(ref t.DoneBytes)), State = t.State.ToString(), t.Error }),
    };

    /// <summary>One self-contained reply: page, styles, and the first screen's content. Nothing else has to load before it shows.</summary>
    string Render(Phone phone, string token) =>
        Page.Replace("/*DATA*/null", JsonSerializer.Serialize(new { Token = token, State = State(phone) }, Json));

    async Task SendPage(HttpContext c, Phone phone, string token)
    {
        Forget(phone.Id);
        c.Response.ContentType = "text/html; charset=utf-8";
        c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src data:; frame-ancestors 'none'; form-action 'none'; base-uri 'none'";
        var html = Encoding.UTF8.GetBytes(Render(phone, token));
        if (c.Request.Headers.AcceptEncoding.ToString().Contains("gzip"))
        {
            // Small enough to arrive in the first burst of packets.
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(html);
            html = packed.ToArray();
            c.Response.Headers.ContentEncoding = "gzip";
        }
        c.Response.ContentLength = html.Length;
        await c.Response.Body.WriteAsync(html, c.RequestAborted);
    }

    // ---- PC to phone ----

    async Task SendFile(HttpContext c, Phone phone, Offered offer)
    {
        var full = offer.Item.Path;
        if (!File.Exists(full)) { await Gone(c); return; }
        await using var source = Open(full);
        var size = source.Length;
        // Lets the phone carry on a download that was cut off, and lets Chrome fetch one big file over several connections.
        long from = 0, to = size - 1;
        c.Response.Headers.AcceptRanges = "bytes";
        var tag = $"\"{size:x}-{File.GetLastWriteTimeUtc(full).Ticks:x}\"";
        c.Response.Headers.ETag = tag;
        // A file that changed since the phone got its first part is sent again from the start.
        var expected = c.Request.Headers.IfRange.ToString();
        if ((expected.Length == 0 || expected == tag) && c.Request.GetTypedHeaders().Range is { Unit.Value: "bytes", Ranges.Count: 1 } range)
        {
            var r = range.Ranges.First();
            if (r.From is null) from = Math.Max(0, size - (r.To ?? 0)); else (from, to) = (r.From.Value, Math.Min(to, r.To ?? to));
            if (from > to) { c.Response.StatusCode = 416; c.Response.Headers.ContentRange = $"bytes */{size}"; return; }
            c.Response.StatusCode = 206;
            c.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
        }
        Attach(c, Path.GetFileName(full), "application/octet-stream");
        c.Response.ContentLength = to - from + 1;
        source.Position = from;
        await Track(c, phone, [offer], full, Path.GetFileName(full), 1, size, from, async (t, ct) =>
        {
            // Reads the next block while the last one is being sent, so the disk and the network work at the same time.
            byte[] now = new byte[Block], next = new byte[Block];
            var left = to - from + 1;
            var n = await source.ReadAsync(now.AsMemory(0, (int)Math.Min(Block, left)), ct);
            while (left > 0)
            {
                if (n == 0) throw new IOException("The file got shorter.");
                left -= n;
                var reading = left > 0 ? source.ReadAsync(next.AsMemory(0, (int)Math.Min(Block, left)), ct).AsTask() : Task.FromResult(0);
                try { await c.Response.Body.WriteAsync(now.AsMemory(0, n), ct); }
                catch { try { await reading; } catch (Exception) { } throw; }
                Interlocked.Add(ref t.DoneBytes, n);
                n = await reading;
                (now, next) = (next, now);
            }
        });
    }

    async Task SendZip(HttpContext c, Phone phone, List<Offered> offers)
    {
        // Looked up again, so files added to a folder since then are included.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = new List<SourceFile>();
        foreach (var item in offers.Select(o => StagedItem.From(o.Item.Path)).OfType<StagedItem>())
        {
            var name = item.Name;
            for (var n = 2; !used.Add(name); n++) name = item.IsFolder ? $"{item.Name} ({n})" : $"{Path.GetFileNameWithoutExtension(item.Name)} ({n}){Path.GetExtension(item.Name)}";
            all.AddRange(item.Files.Select(f => f with { Relative = name + f.Relative[item.Name.Length..] }));
        }
        if (all.Count == 0) { await Gone(c); return; }
        var tops = all.Select(f => f.Relative.Split('/')[0]).Distinct().ToList();
        Attach(c, tops.Count == 1 ? tops[0] + ".zip" : "Ferry files.zip", "application/zip");
        await Track(c, phone, offers, string.Join('|', offers.Select(o => o.Item.Id)), Transfer.TitleFor(tops), all.Count, all.Sum(f => f.Size), 0, async (t, ct) =>
        {
            var missed = new List<string>();
            await using var zip = await ZipArchive.CreateAsync(c.Response.BodyWriter.AsStream(), ZipArchiveMode.Create, true, null, ct);
            var buffer = new byte[Block];
            foreach (var file in all)
            {
                FileStream source;
                try { source = Open(file.FullPath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { missed.Add(file.Relative); Interlocked.Add(ref t.DoneBytes, file.Size); continue; }
                await using (source)
                {
                    // No compression: on a local network, compressing is slower than sending.
                    var entry = zip.CreateEntry(file.Relative, CompressionLevel.NoCompression);
                    var changed = File.GetLastWriteTime(file.FullPath);
                    if (changed.Year is >= 1980 and <= 2107) entry.LastWriteTime = changed;
                    await using var output = await entry.OpenAsync(ct);
                    for (int n; (n = await source.ReadAsync(buffer, ct)) > 0;)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, n), ct);
                        Interlocked.Add(ref t.DoneBytes, n);
                    }
                }
            }
            if (missed.Count == 0) return;
            await using var note = new StreamWriter(await zip.CreateEntry("Not copied.txt").OpenAsync(ct));
            await note.WriteAsync("These files couldn't be read on the PC, so they are not in this download:\r\n\r\n" + string.Join("\r\n", missed));
        });
    }

    /// <summary>Runs one download request and shows it under Transfers. Requests for pieces of the same file count as one download.</summary>
    async Task Track(HttpContext c, Phone phone, List<Offered> offers, string key, string title, int count, long total, long from, Func<Transfer, CancellationToken, Task> send)
    {
        PhoneDownload t;
        lock (_lock)
        {
            var known = engine.TransfersOf(phone.Id).OfType<PhoneDownload>().FirstOrDefault(d => d.Key == key && !d.Finished && !d.Cts.IsCancellationRequested);
            t = known ?? new PhoneDownload
            {
                Key = key, PeerId = phone.Id, PeerName = phone.Name, Incoming = false, Title = title, FileCount = count,
                Total = total, DoneBytes = from, State = TransferState.Active, Via = ViaOf(c),
            };
            t.Live++;
            t.Requests++;
            if (known is null) engine.Track(t);
        }
        var whole = false;
        try
        {
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, t.Cts.Token, _stop.Token);
            await send(t, ct.Token);
            whole = true;
        }
        finally
        {
            bool last;
            lock (_lock) last = --t.Live == 0;
            if (t.Cts.IsCancellationRequested) engine.Finish(t, TransferState.Cancelled);
            else if (last && (whole || t.Requests > 1) && Interlocked.Read(ref t.DoneBytes) >= t.Total) { foreach (var o in offers) o.Taken = true; engine.Finish(t, TransferState.Done); }
            else if (last) _ = EndIfAbandoned(t);
        }
    }

    /// <summary>A phone that lost its connection usually asks for the rest within seconds.</summary>
    async Task EndIfAbandoned(PhoneDownload t)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(250);
            lock (_lock) if (t.Live > 0) return;
            if (t.Cts.IsCancellationRequested) { engine.Finish(t, TransferState.Cancelled); return; }
        }
        engine.Finish(t, TransferState.Failed, "The download didn't finish.");
    }

    /// <summary>Lets other apps keep the file open, so a document being edited can still be copied.</summary>
    static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);

    static string? ViaOf(HttpContext c) => Engine.AdapterOf(c)?.Kind;

    static void Attach(HttpContext c, string name, string type)
    {
        c.Response.ContentType = type;
        c.Response.Headers.ContentDisposition = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(name);
    }

    // ---- Phone to PC ----

    async Task StartUpload(HttpContext c, Phone phone)
    {
        // A folder with many files makes a long list.
        c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 100 << 20;
        var list = await Engine.ReadJson<WireFile[]>(c);
        if (!Engine.Sensible(list)) { c.Response.StatusCode = 400; return; }
        var t = Engine.NewFromPhone(phone.Id, phone.Name, list, null, browser: true, Lanes);
        t.Via = ViaOf(c);
        var problem = engine.Begin(t);
        await c.Response.WriteAsJsonAsync(new { t.Id, Error = problem }, Json);
    }

    /// <summary>After a break: how much of this file has arrived. -1 means all of it.</summary>
    async Task UploadOffset(HttpContext c, Phone phone, string id, string index)
    {
        if (engine.Find(id) is not Incoming { FromPhone: true } t || t.PeerId != phone.Id || !int.TryParse(index, out var i) || i < 0 || i >= t.Parts.Length)
        { c.Response.StatusCode = 404; return; }
        var part = t.Parts[i];
        if (!part.Complete && t.Finished) { c.Response.StatusCode = 410; return; }
        // The old connection may not know yet that it is dead.
        try { part.Current?.Cancel(); } catch (ObjectDisposedException) { }
        for (var n = 0; n < 100 && Volatile.Read(ref part.Busy) != 0; n++) await Task.Delay(20, c.RequestAborted);
        if (Volatile.Read(ref part.Busy) != 0) { c.Response.StatusCode = 503; return; }
        await c.Response.WriteAsJsonAsync(new { Offset = part.Complete ? -1 : part.Received }, Json);
    }
}
