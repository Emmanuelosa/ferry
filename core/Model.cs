using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace Ferry.Core;

public enum TransferState { Waiting, Active, Retrying, Interrupted, Done, Declined, Cancelled, Failed }

public sealed record WireFile(string Path, long Size);
sealed record Hello(string Name, int Port);
sealed record Offer(string Id, string Name, WireFile[] Files);
/// <summary>Offsets say how much of each file the receiver already holds; -1 means all of it.</summary>
sealed record OfferReply(bool Accepted, string? Reason, long[]? Offsets);

public sealed record SourceFile(string FullPath, string Relative, long Size);

public sealed class StagedItem
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required bool IsFolder { get; init; }
    public required List<SourceFile> Files { get; init; }
    public long Size => Files.Sum(f => f.Size);

    public static StagedItem? From(string path)
    {
        path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        if (File.Exists(path))
        {
            var name = System.IO.Path.GetFileName(path);
            return new() { Path = path, Name = name, IsFolder = false, Files = [new(path, name, new FileInfo(path).Length)] };
        }
        if (!Directory.Exists(path)) return null;
        var root = new DirectoryInfo(path);
        var rootName = root.Parent is null ? "Drive " + root.Name[..1] : root.Name;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var files = root.EnumerateFiles("*", options).Select(f => new SourceFile(f.FullName,
            rootName + "/" + System.IO.Path.GetRelativePath(path, f.FullName).Replace('\\', '/'), f.Length)).ToList();
        return new() { Path = path, Name = rootName, IsFolder = true, Files = files };
    }
}

public class Transfer
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string PeerId { get; init; }
    public required string PeerName { get; init; }
    public required bool Incoming { get; init; }
    public required string Title { get; init; }
    public required int FileCount { get; init; }
    public long Total { get; set; }
    public TransferState State { get; set; }
    public string? Error { get; set; }
    public string? Folder { get; set; }
    /// <summary>The kind of connection in use, such as "Thunderbolt".</summary>
    public string? Via { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;

    internal long DoneBytes;
    internal readonly CancellationTokenSource Cts = new();
    readonly Queue<(long Tick, long Bytes)> _samples = [];

    internal sealed record FileView(string Name, long Size, long Done, string State);

    /// <summary>Path, size and bytes moved (-1 once complete) of one file. Only known for transfers from this session.</summary>
    private protected virtual (string Name, long Size, long Done) FileAt(int index) => default;
    internal virtual bool HasFiles => false;

    internal sealed record ItemView(string Name, bool IsFolder, long Size, long Done, string State);
    sealed record Item(string Name, bool IsFolder, long Size, int Files);

    /// <summary>The files and folders that were chosen to send, and which of them each file belongs to. Never changes, so worked out once.</summary>
    (List<Item> Items, int[] Of)? _items;

    (List<Item> Items, int[] Of) Items()
    {
        if (_items is { } known) return known;
        if (!HasFiles) return ([], []);
        var (items, of, at) = (new List<Item>(), new int[FileCount], new Dictionary<string, int>());
        for (var i = 0; i < FileCount; i++)
        {
            var (path, size, _) = FileAt(i);
            var cut = path.AsSpan().IndexOfAny('/', '\\');
            var name = cut < 0 ? path : path[..cut];
            if (!at.TryGetValue(name, out var index)) { at[name] = index = items.Count; items.Add(new(name, cut >= 0, 0, 0)); }
            items[index] = items[index] with { Size = items[index].Size + size, Files = items[index].Files + 1 };
            of[i] = index;
        }
        return (_items = (items, of)).Value;
    }

    internal int ItemCount => Items().Items.Count;

    /// <summary>The chosen files and folders with their progress, in order. Long lists put unfinished ones first and are cut to the limit.</summary>
    internal List<ItemView>? ListItems(int limit)
    {
        if (!HasFiles) return null;
        var (items, of) = Items();
        var (bytes, files, now) = (new long[items.Count], new int[items.Count], -1);
        for (var i = 0; i < of.Length; i++)
        {
            var (_, size, done) = FileAt(i);
            bytes[of[i]] += done < 0 ? size : done;
            if (done < 0) files[of[i]]++; else if (now < 0 && Moving) now = of[i];
        }
        var all = items.Select((item, i) => new ItemView(item.Name, item.IsFolder, item.Size, bytes[i],
            files[i] == item.Files ? "done" : i == now ? "now" : "next"));
        return [.. (items.Count > limit ? all.OrderBy(v => v.State == "done") : all).Take(limit)];
    }

    bool Moving => State is TransferState.Active or TransferState.Retrying or TransferState.Interrupted;

    /// <summary>The file moving now, then the next ones, then completed ones, latest first. Long lists are cut to the limit.</summary>
    internal List<FileView>? ListFiles(int limit)
    {
        if (!HasFiles) return null;
        var left = Enumerable.Range(0, FileCount).Where(i => FileAt(i).Done >= 0);
        var done = Enumerable.Range(0, FileCount).Reverse().Where(i => FileAt(i).Done < 0);
        // Keep some room for completed files while many are still waiting.
        var first = left.Take(limit * 2 / 3).ToList();
        var moving = Moving;
        return [.. first.Concat(done.Take(limit - first.Count)).Select((i, at) =>
        {
            var (name, size, bytes) = FileAt(i);
            return new FileView(name, size, bytes < 0 ? size : bytes, bytes < 0 ? "done" : at == 0 && moving ? "now" : "next");
        })];
    }

    public bool Finished => State is TransferState.Done or TransferState.Declined or TransferState.Cancelled or TransferState.Failed;

    /// <summary>Bytes per second over the last few seconds.</summary>
    public double Speed()
    {
        lock (_samples)
        {
            long now = Environment.TickCount64, bytes = Interlocked.Read(ref DoneBytes);
            if (State != TransferState.Active) { _samples.Clear(); return 0; }
            if (_samples.Count > 0 && bytes < _samples.Last().Bytes) _samples.Clear();
            _samples.Enqueue((now, bytes));
            while (_samples.Count > 2 && now - _samples.Peek().Tick > 3000) _samples.Dequeue();
            var (tick, first) = _samples.Peek();
            return now - tick < 200 ? 0 : (bytes - first) * 1000.0 / (now - tick);
        }
    }

    public static string TitleFor(IReadOnlyList<string> topNames) => topNames.Count switch
    {
        0 => "Files", 1 => topNames[0], _ => $"{topNames[0]} and {topNames.Count - 1} more",
    };
}

sealed class Outgoing : Transfer
{
    public string? Preferred { get; init; }
    public required List<SourceFile> Files { get; init; }
    public bool Accepted;
    /// <summary>Bytes sent of each file, -1 once the other side has confirmed it.</summary>
    public required long[] Progress { get; init; }
    internal override bool HasFiles => true;
    private protected override (string, long, long) FileAt(int i) => (Files[i].Relative, Files[i].Size, Progress[i]);
}

sealed class Incoming(int lanes = 1) : Transfer
{
    public sealed class Part
    {
        public long Received;
        public bool Complete;
        /// <summary>1 while a request is writing this file.</summary>
        public int Busy;
        public volatile CancellationTokenSource? Current;
        public IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    }

    public required WireFile[] Files { get; init; }
    public required string Code { get; init; }
    public Part[] Parts = [];
    /// <summary>How many files may arrive at once. Phones send several, which makes many small photos much quicker.</summary>
    public int Lanes { get; } = lanes;
    public readonly SemaphoreSlim Gate = new(lanes);
    /// <summary>Sent from a phone's browser, which can't add a checksum.</summary>
    public bool FromPhone { get; init; }
    public long Touched;
    /// <summary>When each file was last changed on the phone, so photos keep their dates. 0 if unknown.</summary>
    public long[]? Dates { get; init; }
    /// <summary>The request currently waiting for an answer.</summary>
    public CancellationTokenSource? Asking;
    public readonly TaskCompletionSource<bool> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Trusted;
    public string PartialFolder = "";
    /// <summary>Top-level name as sent, to the free name chosen in the save folder.</summary>
    public readonly Dictionary<string, string> Roots = [];
    public readonly List<string> Reserved = [];

    internal override bool HasFiles => Parts.Length > 0;
    private protected override (string, long, long) FileAt(int i) => (Files[i].Path, Files[i].Size, Parts[i].Complete ? -1 : Parts[i].Received);

    public long[] Offsets() => [.. Parts.Select(p => p.Complete ? -1 : p.Received)];
}

/// <summary>A phone fetching a file or a folder. It may use several connections at once.</summary>
sealed class PhoneDownload : Transfer
{
    public required string Key { get; init; }
    public int Live, Requests;
}

/// <summary>Another device and every path that currently leads to it.</summary>
sealed class Peer(string id)
{
    const int FailedFor = 60_000, MeasuredFor = 30 * 60_000;

    public string Id { get; } = id;
    public string Name = "";
    readonly ConcurrentDictionary<(IPAddress Ip, int Adapter), (int Port, long Speed, long Expires)> _paths = new();
    readonly ConcurrentDictionary<(IPAddress, int), long> _failed = new();
    readonly ConcurrentDictionary<(IPAddress, int), (long Speed, long At)> _measured = new();

    /// <summary>Adapter is the index of ours that reaches it, or 0 if unknown. Speed is the far end's, or 0 if unknown.</summary>
    public void Seen(IPAddress ip, int port, int seconds, long speed = 0, int adapter = 0)
    {
        var expires = Environment.TickCount64 + seconds * 1000;
        _paths.AddOrUpdate((ip, adapter), (port, speed, expires),
            (_, old) => (port, speed > 0 ? speed : old.Speed, Math.Max(old.Expires, expires)));
    }

    /// <summary>Live paths: the preferred kind first, then fastest first. Paths that just failed come last, least recent failure first.</summary>
    public List<Route> Routes(List<LocalAddress> local, string? preferred = null)
    {
        var now = Environment.TickCount64;
        foreach (var (key, path) in _paths)
            if (path.Expires < now) _paths.TryRemove(key, out _);

        var routes = new List<Route>();
        foreach (var (key, path) in _paths)
        {
            LocalAddress? via;
            if (key.Adapter != 0)
            {
                via = local.Where(l => l.Index == key.Adapter).OrderByDescending(l => l.Contains(key.Ip)).FirstOrDefault();
                if (via is null) continue; // That adapter was unplugged or switched off.
            }
            else
            {
                if (_paths.Keys.Any(k => k.Ip.Equals(key.Ip) && k.Adapter != 0 && local.Any(l => l.Index == k.Adapter))) continue;
                via = local.Where(l => l.Contains(key.Ip)).MaxBy(l => l.Speed);
            }
            // A path is as fast as its slower end.
            var speed = via is null ? path.Speed : path.Speed > 0 ? Math.Min(via.Speed, path.Speed) : via.Speed;
            // A recent speed test beats any estimate.
            var tested = _measured.TryGetValue((key.Ip, key.Adapter), out var m) && now - m.At < MeasuredFor;
            if (tested) speed = m.Speed;
            routes.Add(new(new IPEndPoint(key.Ip, path.Port), key.Adapter != 0 ? via!.Address : null, key.Adapter, via?.Kind ?? "Network", speed, tested));
        }
        return [.. routes.OrderBy(FailedAt).ThenByDescending(r => r.Kind == preferred).ThenByDescending(r => r.Speed).ThenBy(r => r.End.Address.ToString())];
    }

    long FailedAt(Route r) =>
        _failed.TryGetValue((r.End.Address, r.Index), out var at) && Environment.TickCount64 - at < FailedFor ? at : 0;

    public void Measured(Route r, long speed) => _measured[(r.End.Address, r.Index)] = (speed, Environment.TickCount64);
    public bool Works(Route r) => FailedAt(r) == 0;
    public void Failed(Route r) => _failed[(r.End.Address, r.Index)] = Environment.TickCount64;
    public void Succeeded(Route r) => _failed.TryRemove((r.End.Address, r.Index), out _);
}
