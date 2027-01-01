using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using QRCoder;

namespace Ferry.Core;

/// <summary>A web page on the local network for devices without Ferry. The secret code in the link is the only key.</summary>
sealed class ShareServer(Engine engine)
{
    const int PreferredPort = 48621, MaxMisses = 20;
    static readonly string Page = ReadPage();

    readonly ConcurrentDictionary<IPAddress, int> _misses = new();
    readonly SemaphoreSlim _gate = new(1);
    WebApplication? _app;
    CancellationTokenSource _stop = new();
    string _code = "";
    int _port;
    (string Url, string Path, int Size) _qr;

    public bool Running => _app is not null;

    static string ReadPage()
    {
        using var reader = new StreamReader(typeof(ShareServer).Assembly.GetManifestResourceStream("share.html")!);
        return reader.ReadToEnd();
    }

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (Running) return;
            _code = RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 10);
            _misses.Clear();
            _stop = new();
            var app = await engine.Listen(PreferredPort, Handle, secure: false);
            _port = Engine.PortOf(app);
            _app = app;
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
            using var quick = new CancellationTokenSource(500);
            try { await app.StopAsync(quick.Token); } catch (OperationCanceledException) { }
            await app.DisposeAsync();
        }
        finally { _gate.Release(); }
    }

    public object Describe(List<LocalAddress> local)
    {
        if (!Running || local.Count == 0) return new { On = Running, Url = "", Qr = "", QrSize = 0 };
        var url = $"http://{local[0].Address}:{_port}/{_code}";
        if (_qr.Url != url) _qr = MakeQr(url);
        return new { On = true, Url = url, Qr = _qr.Path, QrSize = _qr.Size };
    }

    /// <summary>The QR code as an SVG path, one unit per module, with its quiet border included.</summary>
    static (string, string, int) MakeQr(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        var path = new System.Text.StringBuilder();
        for (var y = 0; y < rows.Count; y++)
            for (var x = 0; x < rows.Count; x++)
                if (rows[y][x]) path.Append($"M{x} {y}h1v1h-1z");
        return (url, path.ToString(), rows.Count);
    }

    async Task Handle(HttpContext c)
    {
        var ip = c.Connection.RemoteIpAddress ?? IPAddress.None;
        var path = (c.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (_misses.GetValueOrDefault(ip) >= MaxMisses) { c.Response.StatusCode = 429; return; }
        if (path.Length == 0 || !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(path[0]), System.Text.Encoding.UTF8.GetBytes(_code)))
        {
            if (path is not (["favicon.ico"] or [])) _misses.AddOrUpdate(ip, 1, (_, n) => n + 1);
            c.Response.StatusCode = 404;
            await c.Response.WriteAsync("This link isn't active. Ask for a new one.");
            return;
        }
        var headers = c.Response.Headers;
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers.CacheControl = "no-store";
        try
        {
            switch (c.Request.Method, path[1..])
            {
                case ("GET", []):
                    c.Response.ContentType = "text/html; charset=utf-8";
                    await c.Response.WriteAsync(Page.Replace("__CODE__", _code));
                    break;
                case ("GET", ["list"]):
                    await c.Response.WriteAsJsonAsync(new
                    {
                        Name = engine.Settings.DeviceName,
                        Files = engine.Staged().SelectMany(i => i.Files.Select((f, n) => new { Id = $"{i.Id}/{n}", Name = f.Relative, f.Size })),
                    });
                    break;
                case ("GET", ["f", var item, var n]): await Download(c, item, n); break;
                case ("GET", ["all.zip"]): await DownloadAll(c); break;
                case ("PUT", ["up"]): await Upload(c, ip); break;
                default: c.Response.StatusCode = 404; break;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or BadHttpRequestException)
        {
            if (c.Response.HasStarted) c.Abort(); else c.Response.StatusCode = 500;
        }
    }

    async Task Download(HttpContext c, string item, string n)
    {
        var file = engine.Staged().FirstOrDefault(i => i.Id == item)?.Files.ElementAtOrDefault(int.TryParse(n, out var i) ? i : -1);
        if (file is null || !File.Exists(file.FullPath)) { c.Response.StatusCode = 404; return; }
        var size = new FileInfo(file.FullPath).Length;
        Attach(c, Path.GetFileName(file.FullPath), "application/octet-stream");
        c.Response.ContentLength = size;
        using var ct = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, _stop.Token);
        await c.Response.SendFileAsync(file.FullPath, 0, size, ct.Token);
    }

    async Task DownloadAll(HttpContext c)
    {
        Attach(c, "Ferry files.zip", "application/zip");
        using var ct = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, _stop.Token);
        await using var zip = await ZipArchive.CreateAsync(c.Response.BodyWriter.AsStream(), ZipArchiveMode.Create, true, null, ct.Token);
        foreach (var file in engine.Staged().SelectMany(i => i.Files))
        {
            await using var source = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // No compression: on a local network the disk and CPU are slower than the wire.
            await using var entry = await zip.CreateEntry(file.Relative, CompressionLevel.NoCompression).OpenAsync(ct.Token);
            await source.CopyToAsync(entry, Engine.ChunkSize, ct.Token);
        }
    }

    static void Attach(HttpContext c, string name, string type)
    {
        c.Response.ContentType = type;
        c.Response.Headers.ContentDisposition = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(name);
    }

    async Task Upload(HttpContext c, IPAddress ip)
    {
        c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
        if (c.Request.ContentLength is not { } size) { c.Response.StatusCode = 411; return; }
        var name = Names.Segment(Path.GetFileName(c.Request.Query["name"].ToString()));
        var save = engine.Settings.SaveFolder;
        Directory.CreateDirectory(save);
        if (Engine.FreeSpace(save) is { } free && free < size) { c.Response.StatusCode = 507; return; }
        var t = new Transfer
        {
            PeerId = "", PeerName = "Browser at " + ip.MapToIPv4(), Incoming = true, Title = name, FileCount = 1,
            Total = size, State = TransferState.Active, Folder = save,
        };
        engine.Track(t);
        var partial = Path.Combine(save, $".{t.Id}.ferry-part");
        try
        {
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, t.Cts.Token, _stop.Token);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
            {
                var buffer = new byte[Engine.ChunkSize];
                int n;
                while ((n = await c.Request.Body.ReadAsync(buffer, ct.Token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct.Token);
                    Interlocked.Add(ref t.DoneBytes, n);
                }
            }
            var target = Names.Unique(Path.Combine(save, name));
            File.Move(partial, target);
            Engine.MarkFromNetwork(target);
            engine.Finish(t, TransferState.Done);
        }
        catch (Exception)
        {
            try { File.Delete(partial); } catch (IOException) { }
            if (t.Cts.IsCancellationRequested) engine.Finish(t, TransferState.Cancelled);
            else engine.Finish(t, TransferState.Failed, "The upload was interrupted.");
            throw;
        }
    }
}
