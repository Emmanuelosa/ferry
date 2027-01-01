using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace Ferry.Core;

public sealed partial class Engine
{
    internal const int HashSize = 32, ChunkSize = 256 * 1024;
    static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);

    /// <summary>A problem that trying again won't fix.</summary>
    sealed class FatalException(string message) : Exception(message);

    public string? Send(string peerId, IReadOnlyList<string> paths)
    {
        if (PhoneName(peerId) is { } phone) return SendToPhone(peerId, phone, paths);
        var items = paths.Select(StagedItem.From).OfType<StagedItem>().Where(i => i.Files.Count > 0).ToList();
        if (items.Count == 0) return null;
        // Two items from different folders can share a name; keep them apart on the other side.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<SourceFile>();
        foreach (var item in items)
        {
            var name = item.Name;
            for (var n = 2; !used.Add(name); n++)
                name = item.IsFolder ? $"{item.Name} ({n})" : $"{Path.GetFileNameWithoutExtension(item.Name)} ({n}){Path.GetExtension(item.Name)}";
            files.AddRange(item.Files.Select(f => f with { Relative = name + f.Relative[item.Name.Length..] }));
        }
        var t = new Outgoing
        {
            PeerId = peerId, PeerName = _peers.TryGetValue(peerId, out var p) ? p.Name : "Unnamed PC", Incoming = false,
            Title = Transfer.TitleFor([.. items.Select(i => i.Name)]), FileCount = files.Count, Files = files,
            Preferred = Preferred, Progress = new long[files.Count], Total = files.Sum(f => f.Size), State = TransferState.Waiting,
        };
        Track(t);
        _ = Task.Run(() => RunSend(t));
        return t.Id;
    }

    /// <summary>Picks up an interrupted transfer where it stopped.</summary>
    public void Resume(string id)
    {
        if (_transfers.TryGetValue(id, out var found) && found is Outgoing { State: TransferState.Interrupted } t)
        {
            t.State = TransferState.Retrying;
            t.Error = null;
            _ = Task.Run(() => RunSend(t));
        }
    }

    async Task RunSend(Outgoing t)
    {
        int failures = 0, mismatches = 0;
        while (true)
        {
            var before = Interlocked.Read(ref t.DoneBytes);
            Route? route = null;
            _peers.TryGetValue(t.PeerId, out var peer);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(t.Cts.Token);
            try
            {
                route = peer?.Routes(Network.Local(), t.Preferred).FirstOrDefault() ?? throw new IOException("offline");
                t.Via = route.Kind;
                if (route.Local is not null) _ = WatchAdapter(route.Local, attempt);
                using var client = Client(t.PeerId, from: route.Local);
                var root = $"https://{route.End}";

                var offsets = await MakeOffer(client, root, t, attempt.Token);
                t.Accepted = true;
                offsets.CopyTo(t.Progress, 0);
                before = t.Files.Select((f, i) => offsets[i] < 0 ? f.Size : offsets[i]).Sum();
                Interlocked.Exchange(ref t.DoneBytes, before);
                t.State = TransferState.Active;
                for (var i = 0; i < t.Files.Count; i++)
                    if (offsets[i] >= 0 && !await SendFile(client, root, t, i, offsets[i], attempt.Token))
                    {
                        if (++mismatches >= 3) throw new FatalException($"{Path.GetFileName(t.Files[i].FullPath)} keeps arriving damaged.");
                        throw new IOException("damaged");
                    }
                peer!.Succeeded(route);
                Finish(t, TransferState.Done);
                return;
            }
            catch (OperationCanceledException) when (t.Cts.IsCancellationRequested)
            {
                Finish(t, TransferState.Cancelled);
                await TellCancelled(t);
                return;
            }
            catch (FatalException e)
            {
                if (t.State != TransferState.Waiting) await TellCancelled(t);
                Finish(t, e.Message == "declined" ? TransferState.Declined : e.Message == "cancelled" ? TransferState.Cancelled : TransferState.Failed,
                    e.Message is "declined" or "cancelled" ? null : e.Message);
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
            {
                // Another path that still works: move to it at once and carry on from the same point.
                if (route is not null)
                {
                    peer!.Failed(route);
                    if (peer.Routes(Network.Local(), t.Preferred).FirstOrDefault() is { } next && peer.Works(next))
                    {
                        if (t.Accepted) t.State = TransferState.Retrying;
                        continue;
                    }
                }
                failures = Interlocked.Read(ref t.DoneBytes) > before ? 1 : failures + 1;
                if (!t.Accepted && failures >= 3) { Finish(t, TransferState.Failed, $"Couldn't reach {t.PeerName}."); return; }
                if (failures >= 8) { t.Error = "Connection lost. Resume to carry on from here."; t.State = TransferState.Interrupted; return; }
                if (t.Accepted) t.State = TransferState.Retrying;
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 1 << (failures - 1))), t.Cts.Token); }
                catch (OperationCanceledException) { Finish(t, TransferState.Cancelled); await TellCancelled(t); return; }
            }
            catch (Exception e) { Finish(t, TransferState.Failed, e.Message); return; }
            finally { attempt.Cancel(); }
        }
    }

    /// <summary>Ends the attempt as soon as its adapter disappears, instead of waiting for the connection to time out.</summary>
    static async Task WatchAdapter(IPAddress address, CancellationTokenSource attempt)
    {
        try
        {
            var ct = attempt.Token;
            while (true)
            {
                await Task.Delay(1000, ct);
                if (Network.Local().All(l => !l.Address.Equals(address))) { attempt.Cancel(); return; }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
    }

    async Task<long[]> MakeOffer(HttpClient client, string root, Outgoing t, CancellationToken ct)
    {
        var offer = new Offer(t.Id, Settings.DeviceName, [.. t.Files.Select(f => new WireFile(f.Relative, f.Size))]);
        // The other person has five minutes to answer; wait slightly longer than that.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromMinutes(6));
        using var response = await client.PostAsJsonAsync(root + "/offer", offer, wait.Token);
        if (response.StatusCode == HttpStatusCode.Gone) throw new FatalException("cancelled");
        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge) throw new FatalException("Too many files at once. Zip the folder and send that.");
        if ((int)response.StatusCode is >= 400 and < 500) throw new FatalException($"{t.PeerName} couldn't accept this transfer.");
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<OfferReply>(wait.Token) ?? throw new IOException("empty reply");
        if (!reply.Accepted) throw new FatalException(reply.Reason ?? "declined");
        if (reply.Offsets is null || reply.Offsets.Length != t.Files.Count
            || reply.Offsets.Where((o, i) => o < -1 || o > t.Files[i].Size).Any()) throw new FatalException("The other device sent an invalid reply.");
        return reply.Offsets;
    }

    /// <summary>Returns false if the file arrived but failed its integrity check.</summary>
    async Task<bool> SendFile(HttpClient client, string root, Outgoing t, int index, long offset, CancellationToken ct)
    {
        var file = t.Files[index];
        FileStream source;
        try { source = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new FatalException($"Couldn't read {Path.GetFileName(file.FullPath)}. It may be open in another app, moved or deleted."); }

        await using (source)
        {
            if (source.Length != file.Size) throw new FatalException($"{Path.GetFileName(file.FullPath)} changed while sending.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[ChunkSize];
            for (var left = offset; left > 0;)
            {
                var n = await ReadSource(source, buffer, left, file, ct);
                hash.AppendData(buffer, 0, n);
                left -= n;
            }

            using var alive = CancellationTokenSource.CreateLinkedTokenSource(ct);
            alive.CancelAfter(Stall);
            var content = new BodyContent(file.Size - offset + HashSize, async output =>
            {
                for (var left = file.Size - offset; left > 0;)
                {
                    var n = await ReadSource(source, buffer, left, file, alive.Token);
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), alive.Token);
                    left -= n;
                    Interlocked.Add(ref t.DoneBytes, n);
                    t.Progress[index] += n;
                    alive.CancelAfter(Stall);
                }
                await output.WriteAsync(hash.GetHashAndReset(), alive.Token);
            });
            using var response = await client.PutAsync($"{root}/t/{t.Id}/{index}?offset={offset}", content, alive.Token);
            if (response.StatusCode == HttpStatusCode.Gone) throw new FatalException("cancelled");
            if (response.StatusCode == HttpStatusCode.InsufficientStorage) throw new FatalException($"{t.PeerName} couldn't save the file. Its disk may be full.");
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity) return false;
            response.EnsureSuccessStatusCode();
            t.Progress[index] = -1;
            return true;
        }
    }

    static async Task<int> ReadSource(FileStream source, byte[] buffer, long left, SourceFile file, CancellationToken ct)
    {
        int n;
        try { n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct); }
        catch (IOException) { throw new FatalException($"Couldn't read {Path.GetFileName(file.FullPath)}."); }
        return n > 0 ? n : throw new FatalException($"{Path.GetFileName(file.FullPath)} changed while sending.");
    }

    async Task TellCancelled(Outgoing t)
    {
        try
        {
            var routes = _peers.TryGetValue(t.PeerId, out var peer) ? peer.Routes(Network.Local()) : [];
            if (routes.Count == 0) return;
            using var client = Client(t.PeerId, from: routes[0].Local);
            using var quick = new CancellationTokenSource(3000);
            using var _ = await client.DeleteAsync($"https://{routes[0].End}/t/{t.Id}", quick.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
    }

    sealed class BodyContent(long length, Func<Stream, Task> write) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream);
        protected override bool TryComputeLength(out long size) { size = length; return true; }
    }
}
