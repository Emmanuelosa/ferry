namespace Ferry.Core;

/// <summary>A file or folder on a phone. Path only means something to the connection it came from.</summary>
public sealed record PhoneEntry(string Name, string Path, bool Folder, long Size, long Changed);

/// <summary>Phones plugged in by USB. Calls block, so never make them from the window. There is deliberately no way to delete.</summary>
public interface ICable
{
    List<(string Id, string Name)> Phones();
    List<PhoneEntry> List(string path);
    void Read(string path, Stream output, CancellationToken ct);
    /// <summary>Copies files and folders into Download\Ferry on the phone. Progress runs from 0 to 1.</summary>
    void Send(string phone, IReadOnlyList<string> paths, Action<double> progress, CancellationToken ct);
}

public sealed partial class Engine
{
    /// <summary>Set by the window on systems that can read phones over USB.</summary>
    public ICable? Cable { get; set; }
    volatile List<(string Id, string Name)> _plugged = [];

    /// <summary>Looks for phones on a cable. Called every few seconds, in the background.</summary>
    public void FindPlugged() => _plugged = Cable?.Phones() ?? [];
    bool IsPlugged(string id) => _plugged.Any(p => p.Id == id);

    public Task StartShareAsync() { UpdateSettings(s => s.PhoneLink = true); return _share.StartAsync(); }
    public Task StopShareAsync() { UpdateSettings(s => s.PhoneLink = false); return _share.StopAsync(); }

    internal List<Phone> Phones() { lock (_lock) return [.. Settings.Phones]; }
    internal IEnumerable<Transfer> TransfersOf(string peerId) => _transfers.Values.Where(t => t.PeerId == peerId);
    /// <summary>Unfinished files on their way from a phone's browser.</summary>
    internal IEnumerable<Incoming> PhoneUploads() => _transfers.Values.OfType<Incoming>().Where(t => t.FromPhone && !t.Finished);

    internal IEnumerable<AppDownload> PhoneFetches() => _transfers.Values.OfType<AppDownload>().Where(t => !t.Finished);
    internal bool IsApp(string id) => Phones().Any(p => p.Id == id && p.App);

    internal void AddPhone(Phone phone, int limit) => UpdateSettings(s => s.Phones = [.. s.Phones.Append(phone).OrderByDescending(p => p.Seen).Take(limit)]);

    /// <summary>Disconnects a phone for good. It has to scan a new code to come back.</summary>
    public void RemovePhone(string id)
    {
        UpdateSettings(s => s.Phones = [.. s.Phones.Where(p => p.Id != id)]);
        foreach (var t in TransfersOf(id)) Cancel(t.Id);
        _share.Nudge(id);
    }

    string? PhoneName(string id) => _plugged.Where(p => p.Id == id).Select(p => p.Name).FirstOrDefault() ?? Phones().FirstOrDefault(p => p.Id == id)?.Name;

    IEnumerable<DeviceView> PhoneDevices() =>
        _plugged.Select(p => new DeviceView(p.Id, p.Name, true, [new("USB cable", 0, false, "", true)], false, "", "usb"))
            .Concat(!_share.Running ? [] : Phones().OrderByDescending(p => p.Seen).Select(p =>
                new DeviceView(p.Id, p.Name, _share.Online(p.Id), _share.Online(p.Id) ? [new("Wi-Fi", 0, false, "", true)] : [], false, "", p.App ? "app" : "wifi", _share.SharedVersion(p.Id), _share.Waiting(p.Id))));

    /// <summary>What is in a folder on the phone; an empty path is the top.</summary>
    public List<PhoneEntry> ListPhone(string id, string path) =>
        IsPlugged(id) ? Cable!.List(path.Length == 0 ? id : path) : IsApp(id) ? _share.ListApp(id, path) : _share.ListShared(id, path);

    /// <summary>Copies the chosen files and folders from the phone into the save folder.</summary>
    public void CopyFromPhone(string id, IReadOnlyList<PhoneEntry> chosen)
    {
        if (PhoneName(id) is not { } name) throw new IOException("The phone is no longer connected.");
        if (!IsPlugged(id) && IsApp(id)) { _share.FetchApp(id, name, [.. chosen.Select(c => c.Path)]); return; }
        if (!IsPlugged(id)) { _share.Fetch(id, name, [.. chosen.Select(c => c.Path)]); return; }

        var found = new List<(string Relative, PhoneEntry File)>();
        void Walk(string folder, string path)
        {
            foreach (var e in Cable!.List(path))
                if (e.Folder) Walk(folder + "/" + e.Name, e.Path); else found.Add((folder + "/" + e.Name, e));
        }
        foreach (var c in chosen) if (c.Folder) Walk(c.Name, c.Path); else found.Add((c.Name, c));
        if (found.Count == 0) throw new IOException("There are no files in that selection.");
        if (found.Count > MaxFiles) throw new IOException("That is too many files at once. Choose fewer folders.");

        var t = NewFromPhone(id, name, [.. found.Select(f => new WireFile(f.Relative, f.File.Size))], [.. found.Select(f => f.File.Changed)], browser: false, 1);
        t.Via = "USB cable";
        Begin(t);
        new Thread(() => RunCable(t, [.. found.Select(f => f.File.Path)])) { IsBackground = true, Name = "Phone copy" }.Start();
    }

    internal static Incoming NewFromPhone(string id, string name, WireFile[] files, long[]? dates, bool browser, int lanes) => new(lanes)
    {
        PeerId = id, PeerName = name, Incoming = true, FromPhone = browser, Files = files, Dates = dates, FileCount = files.Length,
        Title = Transfer.TitleFor([.. files.Select(f => Names.Segments(f.Path)[0]).Distinct()]), Total = files.Sum(f => f.Size),
        Code = "", State = TransferState.Active, Touched = Environment.TickCount64,
    };

    /// <summary>Checks for space, makes folders and shows the transfer. Returns the problem, if there is one.</summary>
    internal string? Begin(Incoming t)
    {
        var problem = Prepare(t);
        Track(t);
        if (problem is not null) Finish(t, TransferState.Failed, problem);
        return problem;
    }

    void RunCable(Incoming t, string[] paths)
    {
        for (var i = 0; i < paths.Length && !t.Finished; i++)
        {
            t.Gate.Wait();
            try
            {
                if (t.Finished) return;
                var (part, size) = (t.Parts[i], t.Files[i].Size);
                var partial = Path.Combine(t.PartialFolder, i.ToString());
                // A cut cable can look like the end of a file. iPhones also convert some photos, which changes their size.
                // So a file of an unexpected length is read twice, and accepted only if the second is complete or both agree.
                long got = ReadCable(t, part, paths[i], partial);
                if (got != size)
                {
                    var again = ReadCable(t, part, paths[i], partial);
                    if (again != size && again != got) throw new IOException("The phone keeps sending different lengths.");
                    got = again;
                }
                SaveFile(t, i, partial);
                part.Complete = true;
                if (got != size) { t.Files[i] = t.Files[i] with { Size = got }; t.Total += got - size; }
            }
            catch (DiskException) { EndIncoming(t, TransferState.Failed, "Couldn't save the file. The disk may be full or the folder unavailable."); }
            catch (Exception) when (t.Cts.IsCancellationRequested) { return; }
            catch (Exception) { EndIncoming(t, TransferState.Failed, $"Couldn't read {Path.GetFileName(t.Files[i].Path)}. Check the cable and that the phone is unlocked."); }
            finally { t.Gate.Release(); }
        }
        if (t.Finished) return;
        Finish(t, TransferState.Done);
        DeleteFolder(t.PartialFolder);
    }

    long ReadCable(Incoming t, Incoming.Part part, string path, string partial)
    {
        Interlocked.Add(ref t.DoneBytes, -part.Received);
        part.Received = 0;
        using var file = OpenPartial(partial, 0);
        Cable!.Read(path, new Counted(file, n => { part.Received += n; Interlocked.Add(ref t.DoneBytes, n); }), t.Cts.Token);
        return part.Received;
    }

    sealed class Counted(FileStream inner, Action<int> wrote) : Stream
    {
        public override void Write(byte[] b, int offset, int count)
        {
            try { inner.Write(b, offset, count); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException(e); }
            wrote(count);
        }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => inner.Length; public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { } public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
    }

    /// <summary>Over USB the files go straight onto the phone. Over Wi-Fi they wait on its page for a tap, as browsers require.</summary>
    string? SendToPhone(string id, string name, IReadOnlyList<string> paths)
    {
        var items = paths.Select(StagedItem.From).OfType<StagedItem>().Where(i => i.Files.Count > 0).ToList();
        if (items.Count == 0) return null;
        if (!IsPlugged(id) && IsApp(id)) return _share.SendToApp(id, name, items);
        if (!IsPlugged(id)) { _share.Offer(id, items); return ""; }
        var t = new PhoneDownload
        {
            Key = "", PeerId = id, PeerName = name, Incoming = false, Title = Transfer.TitleFor([.. items.Select(i => i.Name)]),
            FileCount = items.Sum(i => i.Files.Count), Total = items.Sum(i => i.Size), State = TransferState.Active, Via = "USB cable",
        };
        Track(t);
        new Thread(() =>
        {
            try
            {
                Cable!.Send(id, [.. items.Select(i => i.Path)], p => Interlocked.Exchange(ref t.DoneBytes, (long)(t.Total * p)), t.Cts.Token);
                Interlocked.Exchange(ref t.DoneBytes, t.Total);
                Finish(t, TransferState.Done);
            }
            catch (Exception) when (t.Cts.IsCancellationRequested) { Finish(t, TransferState.Cancelled); }
            catch (Exception) { Finish(t, TransferState.Failed, "The phone didn't accept the files. iPhones only accept files over Wi-Fi; scan the code under Phone link."); }
        }) { IsBackground = true, Name = "Phone send" }.Start();
        return t.Id;
    }
}
