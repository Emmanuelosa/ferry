using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Ferry.Core;

public sealed partial class Engine
{
    internal const int MaxFiles = 200_000, MaxWaitingRequests = 10;
    const string PartialName = ".ferry-partial";

    async Task HandlePeer(HttpContext c)
    {
        if (c.Connection.ClientCertificate is not { } certificate) { c.Response.StatusCode = 401; return; }
        var peerId = Identity.IdOf(certificate);
        var path = (c.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            switch (c.Request.Method, path)
            {
                case ("POST", ["hello"]): await HandleHello(c, peerId); break;
                case ("POST", ["offer"]): await HandleOffer(c, peerId); break;
                case ("POST", ["speed"]): await HandleSpeed(c); break;
                case ("PUT", ["t", var id, var index]) when int.TryParse(index, out var i): await HandleFile(c, peerId, id, i); break;
                case ("DELETE", ["t", var id]):
                    if (_transfers.TryGetValue(id, out var t) && t is Incoming incoming && t.PeerId == peerId)
                        EndIncoming(incoming, TransferState.Cancelled, null);
                    break;
                default: c.Response.StatusCode = 404; break;
            }
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            if (!c.Response.HasStarted) c.Response.StatusCode = (e as BadHttpRequestException)?.StatusCode ?? 400;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { c.Abort(); }
    }

    internal static async Task<T> ReadJson<T>(HttpContext c) =>
        await JsonSerializer.DeserializeAsync<T>(c.Request.Body, JsonSerializerOptions.Web, c.RequestAborted) ?? throw new JsonException();

    async Task HandleHello(HttpContext c, string peerId)
    {
        var hello = await ReadJson<Hello>(c);
        if (peerId != Id && hello.Port is > 0 and < 65536)
            PeerSeen(peerId, Names.Clean(hello.Name), c.Connection.RemoteIpAddress!, hello.Port, 30, 0, AdapterOf(c)?.Index ?? 0);
        await c.Response.WriteAsJsonAsync(new Hello(Settings.DeviceName, Port));
    }

    internal static LocalAddress? AdapterOf(HttpContext c) =>
        c.Connection.LocalIpAddress is { } ip ? Network.Local().FirstOrDefault(l => l.Address.Equals(ip.MapToIPv4())) : null;

    internal static bool Sensible(WireFile[]? files) => files is { Length: > 0 and <= MaxFiles }
        && files.All(f => f is not null && !string.IsNullOrEmpty(f.Path) && f.Path.Length <= 4000 && f.Size is >= 0 and <= 1L << 46);

    async Task HandleOffer(HttpContext c, string peerId)
    {
        var offer = await ReadJson<Offer>(c);
        if (offer.Id is not { Length: 32 } || !offer.Id.All(char.IsAsciiHexDigitLower) || !Sensible(offer.Files))
        { c.Response.StatusCode = 400; return; }

        if (_transfers.TryGetValue(offer.Id, out var known))
        {
            if (known is not Incoming again || known.PeerId != peerId) { c.Response.StatusCode = 403; return; }
            again.Via = AdapterOf(c)?.Kind;
            await Reconnect(c, again, offer);
            return;
        }

        var tops = offer.Files.Select(f => Names.Segments(f.Path)[0]).Distinct().ToList();
        var t = new Incoming
        {
            Id = offer.Id, PeerId = peerId, PeerName = Names.Clean(offer.Name), Incoming = true, Title = Transfer.TitleFor(tops),
            FileCount = offer.Files.Length, Files = offer.Files, Total = offer.Files.Sum(f => f.Size),
            Code = Identity.PairCode(Id, peerId), State = TransferState.Waiting, Trusted = IsTrusted(peerId),
            Via = AdapterOf(c)?.Kind,
        };
        if (!t.Trusted && _transfers.Values.Count(x => x is Incoming { State: TransferState.Waiting }) >= MaxWaitingRequests)
        { c.Response.StatusCode = 503; return; }
        if (!_transfers.TryAdd(t.Id, t)) { c.Response.StatusCode = 409; return; }

        await Decide(c, t);
    }

    /// <summary>Waits for the person to answer, then replies. If the sender switched paths meanwhile, the newest request takes over.</summary>
    async Task Decide(HttpContext c, Incoming t)
    {
        var accepted = t.Trusted;
        if (!accepted)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, t.Cts.Token);
            try { Interlocked.Exchange(ref t.Asking, wait)?.Cancel(); }
            catch (ObjectDisposedException) { /* The earlier request has already ended. */ }
            try
            {
                accepted = await t.Answer.Task.WaitAsync(TimeSpan.FromMinutes(5), wait.Token);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException)
            {
                // The sender went away before anyone answered. Forget it so a retry can ask again.
                if (!t.Cts.IsCancellationRequested && t.Asking == wait) _transfers.TryRemove(t.Id, out _);
                throw;
            }
        }
        if (!accepted) { Finish(t, TransferState.Declined); await c.Response.WriteAsJsonAsync(new OfferReply(false, "declined", null)); return; }

        if (Prepare(t) is { } problem)
        {
            Finish(t, TransferState.Failed, problem);
            await c.Response.WriteAsJsonAsync(new OfferReply(false, $"{Settings.DeviceName}: {problem}", null));
            return;
        }
        await c.Response.WriteAsJsonAsync(new OfferReply(true, null, t.Offsets()));
    }

    async Task Reconnect(HttpContext c, Incoming t, Offer offer)
    {
        if (t.State is TransferState.Cancelled or TransferState.Failed or TransferState.Declined) { c.Response.StatusCode = 410; return; }
        if (!t.Files.SequenceEqual(offer.Files)) { c.Response.StatusCode = 409; return; }
        if (t.State == TransferState.Waiting) { await Decide(c, t); return; }
        // A dead connection may not have noticed yet; stop it before reporting how far we got.
        foreach (var part in t.Parts)
            try { part.Current?.Cancel(); } catch (ObjectDisposedException) { /* It just ended. */ }
        await t.Gate.WaitAsync(c.RequestAborted);
        long[] offsets;
        try { offsets = t.Offsets(); }
        finally { t.Gate.Release(); }
        if (!t.Finished) t.State = TransferState.Active;
        await c.Response.WriteAsJsonAsync(new OfferReply(true, null, offsets));
    }

    public void Answer(string id, bool accept, bool trust)
    {
        if (!_transfers.TryGetValue(id, out var found) || found is not Incoming t) return;
        if (accept && trust)
        {
            lock (_lock) { Settings.Trusted[t.PeerId] = t.PeerName; SaveSettings(); }
            t.Trusted = true;
        }
        t.Answer.TrySetResult(accept);
    }

    /// <summary>Reserves names and checks disk space. Returns a message if the files can't be saved.</summary>
    internal string? Prepare(Incoming t)
    {
        var save = Settings.SaveFolder;
        try
        {
            Directory.CreateDirectory(save);
            if (FreeSpace(save) is { } free && free < t.Total) return "Not enough disk space.";
            var partials = Directory.CreateDirectory(Path.Combine(save, PartialName));
            if (OperatingSystem.IsWindows()) partials.Attributes |= FileAttributes.Hidden;
            t.PartialFolder = Directory.CreateDirectory(Path.Combine(partials.FullName, t.Id)).FullName;
            t.Folder = save;
            foreach (var file in t.Files)
            {
                var segments = Names.Segments(file.Path);
                if (segments.Length == 1 || t.Roots.ContainsKey(segments[0])) continue;
                var folder = Names.Unique(Path.Combine(save, segments[0]));
                Directory.CreateDirectory(folder);
                t.Reserved.Add(folder);
                t.Roots[segments[0]] = Path.GetFileName(folder);
            }
            t.Parts = [.. t.Files.Select(_ => new Incoming.Part())];
            t.State = TransferState.Active;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "The save folder can't be written to."; }
    }

    internal static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Receives the rest of one file. PCs follow it with a checksum; browsers can't, so there only the length is checked.</summary>
    internal async Task HandleFile(HttpContext c, string peerId, string id, int index, bool hashed = true)
    {
        if (!_transfers.TryGetValue(id, out var found) || found is not Incoming t || t.PeerId != peerId || t.FromPhone == hashed || index < 0 || index >= t.Parts.Length)
        { c.Response.StatusCode = 404; return; }
        c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;

        var (part, size) = (t.Parts[index], t.Files[index].Size);
        await t.Gate.WaitAsync(c.RequestAborted);
        var mine = Interlocked.CompareExchange(ref part.Busy, 1, 0) == 0;
        try
        {
            if (t.Finished) { c.Response.StatusCode = 410; return; }
            if (!mine) { c.Response.StatusCode = 409; return; }
            if (t.FromPhone) (t.State, t.Touched) = (TransferState.Active, Environment.TickCount64);
            if (part.Complete || !long.TryParse(c.Request.Query["offset"], out var offset) || offset != part.Received
                || c.Request.ContentLength != size - offset + (hashed ? HashSize : 0))
            { c.Response.StatusCode = 409; return; }

            using var alive = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, t.Cts.Token);
            part.Current = alive;
            var partial = Path.Combine(t.PartialFolder, index.ToString());
            try
            {
                await using (var output = OpenPartial(partial, offset))
                {
                    var buffer = new byte[ChunkSize];
                    while (part.Received < size)
                    {
                        alive.CancelAfter(Stall);
                        var n = (int)Math.Min(buffer.Length, size - part.Received);
                        await c.Request.Body.ReadExactlyAsync(buffer.AsMemory(0, n), alive.Token);
                        // Not cancellable: what was hashed must match what was written, or a resume would be wrong.
                        await WriteDisk(output, buffer.AsMemory(0, n));
                        if (hashed) part.Hash.AppendData(buffer, 0, n);
                        part.Received += n;
                        Interlocked.Add(ref t.DoneBytes, n);
                        t.Touched = Environment.TickCount64;
                    }
                }
                alive.CancelAfter(Stall);
                var expected = new byte[hashed ? HashSize : 0];
                await c.Request.Body.ReadExactlyAsync(expected, alive.Token);
                if (hashed && !CryptographicOperations.FixedTimeEquals(expected, part.Hash.GetHashAndReset()))
                {
                    Interlocked.Add(ref t.DoneBytes, -size);
                    part.Received = 0;
                    c.Response.StatusCode = 422;
                    return;
                }
                SaveFile(t, index, partial);
                part.Complete = true;
                part.Hash.Dispose();
                if (t.Parts.All(p => p.Complete)) { Finish(t, TransferState.Done); DeleteFolder(t.PartialFolder); }
            }
            catch (DiskException)
            {
                c.Response.StatusCode = 507;
                _ = Task.Run(() => EndIncoming(t, TransferState.Failed, "Couldn't save the file. The disk may be full or the folder unavailable."));
            }
            catch (Exception) when (t.Cts.IsCancellationRequested) { c.Response.StatusCode = 410; }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // The finished hash can't be continued, so a break during the final 32 bytes restarts this file.
                if (hashed && part.Received == size && !part.Complete)
                {
                    Interlocked.Add(ref t.DoneBytes, -size);
                    part.Received = 0;
                    _ = part.Hash.GetHashAndReset();
                }
                if (!t.Finished) t.State = TransferState.Retrying;
                throw;
            }
            finally { part.Current = null; }
        }
        finally
        {
            if (mine) Volatile.Write(ref part.Busy, 0);
            t.Gate.Release();
        }
    }

    sealed class DiskException(Exception inner) : Exception(inner.Message, inner);

    static FileStream OpenPartial(string path, long offset)
    {
        try
        {
            var stream = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous);
            stream.SetLength(offset);
            stream.Position = offset;
            return stream;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException(e); }
    }

    static async Task WriteDisk(FileStream output, ReadOnlyMemory<byte> data)
    {
        try { await output.WriteAsync(data); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException(e); }
    }

    void SaveFile(Incoming t, int index, string partial)
    {
        try
        {
            var segments = Names.Segments(t.Files[index].Path);
            if (segments.Length > 1) segments[0] = t.Roots[segments[0]];
            var target = Path.Combine([t.Folder!, .. segments]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            lock (_saving) // Two files arriving together may want the same name.
            {
                target = Names.Unique(target);
                File.Move(partial, target, overwrite: false);
            }
            if (!t.Trusted) MarkFromNetwork(target);
            // Last, because marking the file changes its date.
            if (t.Dates?[index] is > 0 and < 32503680000000 and var date) File.SetLastWriteTimeUtc(target, DateTimeOffset.FromUnixTimeMilliseconds(date).UtcDateTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException(e); }
    }

    /// <summary>Tags the file as downloaded, so Windows checks it before running it, as it does for browser downloads.</summary>
    internal static void MarkFromNetwork(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { /* FAT and some network drives can't store it. */ }
    }

    internal void EndIncoming(Incoming t, TransferState state, string? error)
    {
        if (t.Finished) return;
        Finish(t, state, error);
        t.Answer.TrySetResult(false);
        t.Cts.Cancel();
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < t.Lanes; i++) await t.Gate.WaitAsync();
            try
            {
                DeleteFolder(t.PartialFolder);
                // Folders that were reserved but never received anything.
                foreach (var folder in t.Reserved)
                    try { Directory.Delete(folder, recursive: false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            finally { t.Gate.Release(t.Lanes); }
        });
    }

    static void DeleteFolder(string path)
    {
        if (path.Length == 0) return;
        try { Directory.Delete(path, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void CleanPartials() => DeleteFolder(Path.Combine(Settings.SaveFolder, PartialName));
}
