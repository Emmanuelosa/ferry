using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Ferry.Core;

/// <summary>
/// The Ferry app for Android. Unlike a web page it keeps running with the screen off and can show this PC every folder.
/// It connects over HTTPS and checks this PC's fingerprint. This PC can't call a phone, so the app keeps one request
/// open, and the answer to it is what this PC wants: a folder's contents, files to send, or files to fetch.
/// There is deliberately no request to delete or change anything on the phone.
/// </summary>
sealed partial class ShareServer
{
    const int AppPort = 48622, HoldFor = 20_000, AppOnlineFor = 28_000, AppCodeLength = 24, AppCodeFor = 30 * 60_000;
    static readonly byte[]? Apk = ReadApk();

    public sealed record FoundFile(string Path, string Relative, long Size, long Changed);
    sealed record PairRequest(string Code, string Name, string? Old);
    sealed record AppReply(string? Error, PhoneEntry[]? Items, FoundFile[]? Files);
    sealed record AppProblem(string? Error);
    sealed record Ask(int Id, string Kind, IReadOnlyList<string> Paths, TaskCompletionSource<AppReply> Answer);

    /// <summary>What is waiting for one phone. The version goes up with every change, so the app never misses one.</summary>
    sealed class Mailbox
    {
        public int Version = 1;
        public TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Dictionary<int, Ask> Asks = [];
    }

    readonly ConcurrentDictionary<string, Mailbox> _mail = new();
    /// <summary>By transfer: where on the phone each file is.</summary>
    readonly ConcurrentDictionary<string, string[]> _paths = new();
    /// <summary>Codes that turn a phone's web page into an app connection, with the page's own ID.</summary>
    readonly ConcurrentDictionary<string, (string Page, long Until)> _appCodes = new();
    WebApplication? _appServer;
    int _nextAsk, _appPort;

    static byte[]? ReadApk()
    {
        using var stream = typeof(ShareServer).Assembly.GetManifestResourceStream("Ferry.apk");
        if (stream is null) return null;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // ---- From the phone's web page ----

    async Task SendApk(HttpContext c)
    {
        if (Apk is null) { c.Response.StatusCode = 404; return; }
        Attach(c, "Ferry.apk", "application/vnd.android.package-archive");
        c.Response.ContentLength = Apk.Length;
        await c.Response.Body.WriteAsync(Apk, c.RequestAborted);
    }

    /// <summary>What the page hands to the app: a code that works once, and the fingerprint the app must find here.</summary>
    object NewAppCode(Phone page)
    {
        foreach (var (old, known) in _appCodes) if (known.Page == page.Id || known.Until < Environment.TickCount64) _appCodes.TryRemove(old, out _);
        var code = RandomNumberGenerator.GetString(Letters, AppCodeLength);
        _appCodes[code] = (page.Id, Environment.TickCount64 + AppCodeFor);
        return new { Port = _appPort, Code = code, Key = engine.Id };
    }

    // ---- From the app ----

    async Task HandleApp(HttpContext c)
    {
        var ip = (c.Connection.RemoteIpAddress ?? IPAddress.None).MapToIPv4();
        var path = (c.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            if (path is [{ Length: TokenLength } token, ..])
            {
                var key = Hash(token);
                if (engine.Phones().FirstOrDefault(p => p.App && p.Key == key) is not { } phone) { c.Response.StatusCode = 404; return; }
                _seen[phone.Id] = Environment.TickCount64;
                phone.Seen = DateTimeOffset.Now;
                await ServeApp(c, phone, path[1..]);
                return;
            }
            if (_misses.GetValueOrDefault(ip) >= MaxMisses) { c.Response.StatusCode = 429; return; }
            if (c.Request.Method == "POST" && path is ["pair"] && await Pair(c)) return;
            _misses.AddOrUpdate(ip, 1, (_, n) => n + 1);
            c.Response.StatusCode = 404;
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

    async Task<bool> Pair(HttpContext c)
    {
        var request = await Engine.ReadJson<PairRequest>(c);
        if (!_appCodes.TryRemove(request.Code ?? "", out var known) || known.Until < Environment.TickCount64) return false;
        // The app takes over from the page it was opened from, and from its own earlier connection.
        engine.RemovePhone(known.Page);
        if (request.Old is { Length: TokenLength } old && Hash(old) is var was && engine.Phones().FirstOrDefault(p => p.App && p.Key == was) is { } before) engine.RemovePhone(before.Id);
        var name = Names.Clean(request.Name ?? "");
        var taken = engine.Phones().Select(p => p.Name).ToHashSet();
        var free = name;
        for (var n = 2; taken.Contains(free); n++) free = $"{name} {n}";
        var token = RandomNumberGenerator.GetString(Letters.ToLowerInvariant(), TokenLength);
        var phone = new Phone { Id = Guid.NewGuid().ToString("N"), Name = free, Key = Hash(token), Seen = DateTimeOffset.Now, App = true };
        engine.AddPhone(phone, MaxPhones);
        _seen[phone.Id] = Environment.TickCount64;
        await c.Response.WriteAsJsonAsync(new { Token = token, engine.Settings.DeviceName }, Json);
        return true;
    }

    async Task ServeApp(HttpContext c, Phone phone, string[] path)
    {
        switch (c.Request.Method, path)
        {
            case ("GET", ["next"]): await Next(c, phone); break;
            case ("POST", ["bye"]): _seen.TryRemove(phone.Id, out _); break;
            case ("POST", ["reply", var ask]) when int.TryParse(ask, out var number):
                c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 200 << 20;
                var reply = await Engine.ReadJson<AppReply>(c);
                Ask? asked;
                var box = Mail(phone.Id);
                lock (box) box.Asks.Remove(number, out asked);
                asked?.Answer.TrySetResult(reply);
                break;

            // Phone to PC. The same requests as the web page, except that the app is told paths instead of positions.
            case ("GET", ["want", var id]):
                if (engine.Find(id)?.PeerId == phone.Id && _paths.TryGetValue(id, out var wanted)) await c.Response.WriteAsJsonAsync(wanted, Json);
                else c.Response.StatusCode = 404;
                break;
            case ("POST", ["up"]): await StartUpload(c, phone); break;
            case ("GET", ["up", var id, var index]): await UploadOffset(c, phone, id, index); break;
            case ("PUT", ["up", var id, var index]) when int.TryParse(index, out var i): await engine.HandleFile(c, phone.Id, id, i, hashed: false); break;

            // PC to phone. Only files sent to this phone have a transfer of its own, so nothing else can be asked for.
            case ("GET", ["down", var id]):
                if (Download(phone, id) is { } list) await c.Response.WriteAsJsonAsync(list.Files.Select(f => new { Path = f.Relative, f.Size, Changed = Changed(f.FullPath) }), Json);
                else c.Response.StatusCode = 410;
                break;
            case ("GET", ["down", var id, var index]) when int.TryParse(index, out var i): await SendPart(c, phone, id, i); break;
            case ("POST", ["done", var id]): if (Download(phone, id) is { } whole) engine.Finish(whole, TransferState.Done); break;

            case ("POST", ["fail", var id]):
                var problem = (await Engine.ReadJson<AppProblem>(c)).Error;
                if (engine.Find(id) is not { Finished: false } t || t.PeerId != phone.Id) break;
                if (string.IsNullOrWhiteSpace(problem)) engine.Cancel(id);
                else if (t is Incoming incoming) engine.EndIncoming(incoming, TransferState.Failed, Say(problem));
                else engine.Finish(t, TransferState.Failed, Say(problem));
                break;
            default: c.Response.StatusCode = 404; break;
        }
    }

    /// <summary>Waits until there is something new for the phone, or long enough to show that it is still there.</summary>
    async Task Next(HttpContext c, Phone phone)
    {
        _ = int.TryParse(c.Request.Query["v"], out var known);
        var box = Mail(phone.Id);
        Task changed;
        lock (box) changed = box.Version == known ? box.Changed.Task : Task.CompletedTask;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, _stop.Token);
        await Task.WhenAny(changed, Task.Delay(HoldFor, stop.Token));
        stop.Token.ThrowIfCancellationRequested();
        // Removed while it was waiting.
        if (engine.Phones().All(p => p.Id != phone.Id)) { c.Response.StatusCode = 404; return; }
        _seen[phone.Id] = Environment.TickCount64;
        int version;
        object[] asks;
        lock (box) (version, asks) = (box.Version, [.. box.Asks.Values.Select(a => new { a.Id, a.Kind, a.Paths })]);
        var mine = engine.TransfersOf(phone.Id).Where(t => !t.Finished).ToList();
        await c.Response.WriteAsJsonAsync(new
        {
            Version = version, engine.Settings.DeviceName, Asks = asks,
            Send = mine.Where(t => _paths.ContainsKey(t.Id)).Select(t => new { t.Id, t.Title, t.Total }),
            Receive = mine.OfType<AppDownload>().Select(t => new { t.Id, t.Title, t.Total }),
        }, Json);
    }

    /// <summary>Text from the phone, kept to one short line.</summary>
    static string Say(string text) { text = new string([.. text.Where(c => !char.IsControl(c))]); return text.Length > 200 ? text[..200] : text; }

    Mailbox Mail(string phone) => _mail.GetOrAdd(phone, _ => new());

    /// <summary>Wakes the request the app keeps open.</summary>
    public void Nudge(string phone)
    {
        var box = Mail(phone);
        TaskCompletionSource was;
        lock (box) { box.Version++; was = box.Changed; box.Changed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        was.TrySetResult();
    }

    AppReply AskApp(string phone, string kind, IReadOnlyList<string> paths, int seconds)
    {
        if (!Online(phone)) throw new IOException("The phone isn't connected. Open the Ferry app on it.");
        var ask = new Ask(Interlocked.Increment(ref _nextAsk), kind, paths, new(TaskCreationOptions.RunContinuationsAsynchronously));
        var box = Mail(phone);
        lock (box) box.Asks[ask.Id] = ask;
        Nudge(phone);
        try
        {
            if (!ask.Answer.Task.Wait(seconds * 1000)) throw new IOException("The phone didn't answer. Check that it is on the same network.");
            var reply = ask.Answer.Task.Result;
            return string.IsNullOrWhiteSpace(reply.Error) ? reply : throw new IOException(Say(reply.Error));
        }
        finally { lock (box) box.Asks.Remove(ask.Id); }
    }

    public List<PhoneEntry> ListApp(string phone, string path) =>
        [.. (AskApp(phone, "list", [path], 25).Items ?? []).Where(i => i is { Name.Length: > 0, Path.Length: > 0, Size: >= 0 })];

    public void FetchApp(string phone, string name, IReadOnlyList<string> paths)
    {
        var files = AskApp(phone, "find", paths, 120).Files ?? [];
        if (files.Length == 0) throw new IOException("There are no files in that selection.");
        if (files.Length > Engine.MaxFiles) throw new IOException("That is too many files at once. Choose fewer folders.");
        WireFile[] wire = [.. files.Select(f => new WireFile(f.Relative, f.Size))];
        if (!Engine.Sensible(wire)) throw new IOException("The phone sent a list this PC can't use.");
        var t = Engine.NewFromPhone(phone, name, wire, [.. files.Select(f => f.Changed)], browser: true, Lanes);
        t.Via = "Wi-Fi";
        _paths[t.Id] = [.. files.Select(f => f.Path)];
        if (engine.Begin(t) is not null) { _paths.TryRemove(t.Id, out _); return; }
        Nudge(phone);
    }

    public string SendToApp(string phone, string name, List<StagedItem> items)
    {
        var (files, used) = (new List<SourceFile>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var item in items)
        {
            var top = item.Name;
            for (var n = 2; !used.Add(top); n++) top = item.IsFolder ? $"{item.Name} ({n})" : $"{Path.GetFileNameWithoutExtension(item.Name)} ({n}){Path.GetExtension(item.Name)}";
            files.AddRange(item.Files.Select(f => f with { Relative = top + f.Relative[item.Name.Length..] }));
        }
        var t = new AppDownload
        {
            PeerId = phone, PeerName = name, Incoming = false, Title = Transfer.TitleFor([.. items.Select(i => i.Name)]), FileCount = files.Count,
            Total = files.Sum(f => f.Size), State = TransferState.Active, Via = "Wi-Fi", Files = files, Progress = new long[files.Count], Touched = Environment.TickCount64,
        };
        t.Cts.Token.Register(() => engine.Finish(t, TransferState.Cancelled));
        engine.Track(t);
        Nudge(phone);
        return t.Id;
    }

    AppDownload? Download(Phone phone, string id) => engine.Find(id) is AppDownload { Finished: false } t && t.PeerId == phone.Id ? t : null;

    static long Changed(string path)
    {
        try { return new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    async Task SendPart(HttpContext c, Phone phone, string id, int index)
    {
        if (Download(phone, id) is not { } t || index < 0 || index >= t.Files.Count) { c.Response.StatusCode = 410; return; }
        var file = t.Files[index];
        if (!long.TryParse(c.Request.Query["offset"], out var offset) || offset < 0 || offset > file.Size) { c.Response.StatusCode = 400; return; }
        try
        {
            await using var source = Open(file.FullPath);
            if (source.Length != file.Size) { c.Response.StatusCode = 409; return; }
            source.Position = offset;
            c.Response.ContentLength = file.Size - offset;
            t.Set(index, offset);
            t.State = TransferState.Active;
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, t.Cts.Token, _stop.Token);
            var buffer = new byte[Block];
            for (int n; (n = await source.ReadAsync(buffer, ct.Token)) > 0;)
            {
                await c.Response.Body.WriteAsync(buffer.AsMemory(0, n), ct.Token);
                t.Set(index, offset += n);
            }
            if (offset == file.Size) t.Complete(index);
        }
        catch (Exception e) when (!c.Response.HasStarted && e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { c.Response.StatusCode = 409; }
        catch (Exception) when (!t.Finished) { t.State = TransferState.Retrying; throw; }
    }
}

/// <summary>Files on their way to the Ferry app, which fetches them one by one.</summary>
sealed class AppDownload : Transfer
{
    public required List<SourceFile> Files { get; init; }
    /// <summary>Bytes sent of each file, -1 once all of it has gone.</summary>
    public required long[] Progress { get; init; }
    public long Touched;

    public void Set(int index, long bytes)
    {
        lock (Progress)
        {
            DoneBytes += bytes - (Progress[index] < 0 ? Files[index].Size : Progress[index]);
            Progress[index] = bytes;
            Touched = Environment.TickCount64;
        }
    }

    public void Complete(int index) { lock (Progress) Progress[index] = -1; }

    internal override bool HasFiles => true;
    private protected override (string, long, long) FileAt(int i) => (Files[i].Relative, Files[i].Size, Progress[i]);
}
