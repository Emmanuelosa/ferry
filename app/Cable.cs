using System.Runtime.InteropServices;
using Ferry.Core;
using FileTime = System.Runtime.InteropServices.ComTypes.FILETIME;
using IStream = System.Runtime.InteropServices.ComTypes.IStream;

namespace Ferry.App;

/// <summary>
/// Phones on a USB cable, through the same part of Windows that File Explorer uses, so nothing has to be installed.
/// A path is the name Windows gives an item, which also works for ordinary folders.
/// </summary>
sealed class Cable : ICable
{
    const uint ParsingName = 0x80028000, IsFolder = 0x20000000, IsStream = 0x00400000;
    const string ThisPc = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    static Guid _enumItems = new("94f60519-2850-4924-aa5a-d15e84868039"), _stream = new("1CEBB3AB-7C10-499a-A417-92CA16C4CB83");
    static readonly Guid Storage = new("B725F130-47EF-101A-A5F1-02608C9EEBAC");

    // Windows expects this work on a single-threaded apartment of its own.
    static T Run<T>(Func<T> work)
    {
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? problem = null;
        var thread = new Thread(() => { try { result = work(); } catch (Exception e) { problem = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        problem?.Throw();
        return result;
    }

    public List<(string Id, string Name)> Phones() => Run(() =>
    {
        try { return Children(Item(ThisPc)).Select(i => (Id: Text(i, ParsingName), Item: i)).Where(x => x.Id.Contains(@"\\?\usb#", StringComparison.OrdinalIgnoreCase)).Select(x => (x.Id, Names.Clean(Text(x.Item, 0)))).ToList(); }
        catch (COMException) { return []; }
    });

    public List<PhoneEntry> List(string path) => Run(() => Translate(() => Children(Item(path)).Select(Describe).ToList()));

    public void Read(string path, Stream output, CancellationToken ct) => Run(() => Translate(() =>
    {
        var iid = typeof(IStream).GUID;
        Check(Item(path).BindToHandler(0, ref _stream, ref iid, out var found));
        var source = (IStream)found;
        var count = Marshal.AllocCoTaskMem(4);
        try
        {
            var buffer = new byte[1 << 20];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                source.Read(buffer, buffer.Length, count);
                var n = Marshal.ReadInt32(count);
                if (n == 0) return true;
                output.Write(buffer, 0, n);
            }
        }
        finally { Marshal.FreeCoTaskMem(count); Marshal.ReleaseComObject(source); }
    }));

    public void Send(string phone, IReadOnlyList<string> paths, Action<double> progress, CancellationToken ct) => Run(() => Translate(() =>
    {
        // Internal storage first, then its Download folder.
        var root = Children(Item(phone)).FirstOrDefault(Folder) ?? throw new IOException("The phone shows no storage.");
        SendInto(Named(root, "Download") ?? Named(root, "Downloads") ?? root, paths, progress, ct);
        return true;
    }));

    /// <summary>For tests, which use an ordinary folder.</summary>
    internal static void SendInto(string folder, IReadOnlyList<string> paths, Action<double> progress, CancellationToken ct) =>
        Run(() => { SendInto(Item(folder), paths, progress, ct); return true; });

    static void SendInto(IShellItem parent, IReadOnlyList<string> paths, Action<double> progress, CancellationToken ct)
    {
        if (Named(parent, "Ferry") is not { } target)
        {
            var make = Operation(null);
            Check(make.NewItem(parent, 0x10, "Ferry", null, null));
            Check(make.PerformOperations());
            target = Named(parent, "Ferry") ?? throw new IOException("Couldn't make a folder on the phone.");
        }
        var sink = new Sink(progress, ct);
        var copy = Operation(sink);
        foreach (var path in paths) Check(copy.CopyItem(Item(Path.GetFullPath(path)), target, null, null));
        var result = copy.PerformOperations();
        ct.ThrowIfCancellationRequested();
        Check(result);
        Check(sink.Problem);
        Check(copy.GetAnyOperationsAborted(out var aborted));
        if (aborted) throw new IOException("The phone stopped the copy.");
    }

    static IFileOperation Operation(Sink? sink)
    {
        var o = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new("3ad05575-8857-4850-9277-11b85bdb8e09"))!)!;
        // No windows, and a name that is taken gets a number, so nothing on the phone is replaced.
        Check(o.SetOperationFlags(0x4 | 0x8 | 0x10 | 0x200 | 0x400 | 0x100000));
        if (sink is not null) Check(o.Advise(sink, out _));
        return o;
    }

    // ---- Items ----

    static T Translate<T>(Func<T> work)
    {
        try { return work(); }
        catch (Exception e) when (e is COMException or InvalidCastException or FileNotFoundException or DirectoryNotFoundException or ArgumentException)
        { throw new IOException("Couldn't read the phone. Check the cable, unlock the phone and try again.", e); }
    }

    static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }

    static IShellItem Item(string path)
    {
        var iid = typeof(IShellItem).GUID;
        Check(SHCreateItemFromParsingName(path, 0, ref iid, out var item));
        return item;
    }

    static IEnumerable<IShellItem> Children(IShellItem folder)
    {
        var iid = typeof(IEnumShellItems).GUID;
        var result = folder.BindToHandler(0, ref _enumItems, ref iid, out var found);
        if (result == 1 || found is null) { Check(result); yield break; }
        Check(result);
        var all = (IEnumShellItems)found;
        while (all.Next(1, out var item, out var n) == 0 && n == 1) yield return item;
    }

    static IShellItem? Named(IShellItem folder, string name) => Children(folder).FirstOrDefault(i => Folder(i) && Describe(i).Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    static string Text(IShellItem item, uint kind)
    {
        if (item.GetDisplayName(kind, out var text) < 0) return "";
        try { return Marshal.PtrToStringUni(text) ?? ""; } finally { Marshal.FreeCoTaskMem(text); }
    }

    // A zip file counts as both a folder and a stream. Treat it as the file it is.
    static bool Folder(IShellItem item) { _ = item.GetAttributes(IsFolder | IsStream, out var a); return (a & IsFolder) != 0 && (a & IsStream) == 0; }

    static PhoneEntry Describe(IShellItem item)
    {
        var (folder, more) = (Folder(item), item as IShellItem2);
        string Get(Guid set, int id) { var key = new Key(set, id); if (more is null || more.GetString(ref key, out var p) < 0) return ""; try { return Marshal.PtrToStringUni(p) ?? ""; } finally { Marshal.FreeCoTaskMem(p); } }
        long Time(int id) { var key = new Key(Storage, id); return more is null || more.GetFileTime(ref key, out var t) < 0 ? 0 : ((long)t.dwHighDateTime << 32 | (uint)t.dwLowDateTime) / 10_000 - 11_644_473_600_000; }
        // File Explorer can be set to hide endings like .jpg, so ask for the real name first.
        var name = Get(new("41CF5AE0-F75A-4806-BD87-59C7D9248EB9"), 100);
        if (name.Length == 0) name = Text(item, 0);
        var type = folder ? "" : Get(new("28636AA6-953D-11D2-B5D6-00C04FD918D0"), 11);
        if (type.Length > 1 && type.StartsWith('.') && !Path.HasExtension(name)) name += type;
        ulong size = 0;
        var sizeKey = new Key(Storage, 12);
        if (!folder) _ = more?.GetUInt64(ref sizeKey, out size);
        var changed = Time(14);
        return new(name, Text(item, ParsingName), folder, (long)size, changed > 0 ? changed : Math.Max(0, Time(15)));
    }

    // ---- Windows interfaces. Only the methods used here have real signatures; the order of all of them matters. ----

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out IShellItem item);

    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct Key(Guid set, int id) { public Guid Set = set; public int Id = id; }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object found);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, out nint name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem2
    {
        void A1(); void A2(); void A3(); void A4(); void A5(); // IShellItem
        void B1(); void B2(); void B3(); void B4(); void B5(); void B6(); void B7();
        [PreserveSig] int GetFileTime(ref Key key, out FileTime time);
        [PreserveSig] int GetInt32(ref Key key, out int value);
        [PreserveSig] int GetString(ref Key key, out nint text);
        [PreserveSig] int GetUInt32(ref Key key, out uint value);
        [PreserveSig] int GetUInt64(ref Key key, out ulong value);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumShellItems { [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched); }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
        void A2();
        [PreserveSig] int SetOperationFlags(uint flags);
        void A4(); void A5(); void A6(); void A7(); void A8(); void A9(); void A10(); void A11(); void A12(); void A13();
        [PreserveSig] int CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void A15(); void NotUsed16(); void NotUsed17();
        [PreserveSig] int NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint f, nint i, nint n);
        [PreserveSig] int PostRenameItem(uint f, nint i, nint n, int r, nint c);
        [PreserveSig] int PreMoveItem(uint f, nint i, nint d, nint n);
        [PreserveSig] int PostMoveItem(uint f, nint i, nint d, nint n, int r, nint c);
        [PreserveSig] int PreCopyItem(uint f, nint i, nint d, nint n);
        [PreserveSig] int PostCopyItem(uint f, nint i, nint d, nint n, int r, nint c);
        [PreserveSig] int PreDeleteItem(uint f, nint i);
        [PreserveSig] int PostDeleteItem(uint f, nint i, int r, nint c);
        [PreserveSig] int PreNewItem(uint f, nint d, nint n);
        [PreserveSig] int PostNewItem(uint f, nint d, nint n, nint t, uint a, int r, nint c);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class Sink(Action<double> progress, CancellationToken ct) : IFileOperationProgressSink
    {
        const int Abort = unchecked((int)0x80004004);
        public int Problem;
        int Go => ct.IsCancellationRequested ? Abort : 0;
        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreCopyItem(uint f, nint i, nint d, nint n) => Go;
        public int PostCopyItem(uint f, nint i, nint d, nint n, int r, nint c) { if (r < 0 && Problem == 0) Problem = r; return Go; }
        public int UpdateProgress(uint total, uint done) { if (total > 0) progress(Math.Min(1, (double)done / total)); return Go; }
        public int PreNewItem(uint f, nint d, nint n) => Go;
        public int PostNewItem(uint f, nint d, nint n, nint t, uint a, int r, nint c) => 0;
        // Ferry only copies. Refuse anything else, whatever asks for it.
        public int PreRenameItem(uint f, nint i, nint n) => Abort;
        public int PostRenameItem(uint f, nint i, nint n, int r, nint c) => 0;
        public int PreMoveItem(uint f, nint i, nint d, nint n) => Abort;
        public int PostMoveItem(uint f, nint i, nint d, nint n, int r, nint c) => 0;
        public int PreDeleteItem(uint f, nint i) => Abort;
        public int PostDeleteItem(uint f, nint i, int r, nint c) => 0;
        public int ResetTimer() => 0; public int PauseTimer() => 0; public int ResumeTimer() => 0;
    }
}
