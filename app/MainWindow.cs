using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Ferry.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Ferry.App;

sealed partial class MainWindow : Form
{
    readonly Engine _engine;
    readonly string _data;
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 200 };
    string _lastState = "";
    int _requests;
    bool _ready, _closing, _checkingFirewall, _findingPhones;
    long _nextPhoneCheck;
    long _nextFirewallCheck;
    bool _mini;
    Rectangle _fullBounds;
    FormWindowState _fullState;

    public MainWindow(Engine engine, string data, EventWaitHandle show)
    {
        (_engine, _data) = (engine, data);
        _engine.Cable = new Cable();
        Text = "Ferry";
        using (var icon = typeof(MainWindow).Assembly.GetManifestResourceStream("ferry.ico")!) Icon = new Icon(icon);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = LogicalToDeviceUnits(new Size(1180, 780));
        MinimumSize = LogicalToDeviceUnits(new Size(520, 560));
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(_web);
        ApplyTheme();
        _tick.Tick += (_, _) => PushState();
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => { if (IsHandleCreated) BeginInvoke(BringForward); }, null, -1, false);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            await _engine.StartAsync();
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_data, "WebView"));
            await _web.EnsureCoreWebView2Async(environment);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, "Ferry couldn't start.\n\n" + error.Message, "Ferry");
            Close();
            return;
        }
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = true;
        core.Settings.IsNonClientRegionSupportEnabled = true; // Lets the mini header drag the window.
        core.WebMessageReceived += OnMessage;
        // The window only ever shows its own page.
        var loaded = false;
        core.NavigationStarting += (_, n) => { if (loaded) n.Cancel = true; loaded = true; };
        core.NewWindowRequested += (_, n) => n.Handled = true;
        using var reader = new StreamReader(typeof(MainWindow).Assembly.GetManifestResourceStream("ui.html")!);
        core.NavigateToString(reader.ReadToEnd());
    }

    void PushState()
    {
        if (!_ready || _closing) return;
        CheckFirewall();
        FindPhones();
        var state = JsonSerializer.SerializeToElement(_engine.Snapshot(), JsonSerializerOptions.Web);
        var json = state.GetRawText();
        if (json == _lastState) return;
        _lastState = json;
        _web.CoreWebView2.PostWebMessageAsJson(json);
        var requests = state.GetProperty("requests").GetArrayLength();
        if (requests > _requests && ActiveForm != this) Flash();
        _requests = requests;
    }

    /// <summary>Every few seconds while a cable is connected, in the background.</summary>
    async void CheckFirewall()
    {
        if (_checkingFirewall || Environment.TickCount64 < _nextFirewallCheck) return;
        _checkingFirewall = true;
        _engine.CableBlocked = await Task.Run(() =>
            Network.Local().Any(l => Network.IsCableAddress(l.Address)) && Firewall.BlocksCable(Environment.ProcessPath!));
        _nextFirewallCheck = Environment.TickCount64 + 5000;
        _checkingFirewall = false;
    }

    /// <summary>Notices phones being plugged in or out.</summary>
    async void FindPhones()
    {
        if (_findingPhones || Environment.TickCount64 < _nextPhoneCheck) return;
        _findingPhones = true;
        try { await Task.Run(_engine.FindPlugged); } catch (Exception e) when (e is COMException or IOException or InvalidCastException) { }
        _nextPhoneCheck = Environment.TickCount64 + 2500;
        _findingPhones = false;
    }

    void Post(object message) => _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, JsonSerializerOptions.Web));

    async Task ListPhone(string id, string path)
    {
        try { var items = await Task.Run(() => _engine.ListPhone(id, path)); Post(new { type = "phoneFiles", id, path, items, error = "" }); }
        catch (IOException e) { Post(new { type = "phoneFiles", id, path, items = Array.Empty<PhoneEntry>(), error = e.Message }); }
    }

    void Toast(string text, bool error = false) =>
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "toast", text, error }));

    async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            var m = message.RootElement;
            string Get(string name) => m.GetProperty(name).GetString() ?? "";
            string[] List(string name) => [.. m.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];
            switch (Get("cmd"))
            {
                case "ready": _ready = true; _lastState = ""; _tick.Start(); break;
                case "addFiles":
                    using (var pick = new OpenFileDialog { Multiselect = true, Title = "Add files to send" })
                        if (pick.ShowDialog(this) == DialogResult.OK) await Stage(pick.FileNames);
                    break;
                case "addFolder":
                    using (var pick = new FolderBrowserDialog { Description = "Add a folder to send", UseDescriptionForTitle = true })
                        if (pick.ShowDialog(this) == DialogResult.OK) await Stage([pick.SelectedPath]);
                    break;
                case "dropped":
                    var paths = e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).Where(p => p.Length > 0).ToArray();
                    if (Get("peer") is { Length: > 0 } target)
                    {
                        if (await Task.Run(() => _engine.Send(target, paths)) is null) Toast("There was nothing to send in that drop.", true);
                    }
                    else await Stage(paths);
                    break;
                case "unstage": _engine.Unstage(Get("id")); break;
                case "clearStaged": _engine.Unstage(null); break;
                case "send": var peers = List("peers"); await Task.Run(() => _engine.SendStaged(peers)); break;
                case "answer": _engine.Answer(Get("id"), m.GetProperty("accept").GetBoolean(), m.GetProperty("trust").GetBoolean()); break;
                case "cancel": _engine.Cancel(Get("id")); break;
                case "resume": _engine.Resume(Get("id")); break;
                case "clearHistory": _engine.ClearHistory(); break;
                case "openFolder": OpenFolder(_engine.Find(Get("id"))?.Folder); break;
                case "openSaveFolder": Directory.CreateDirectory(_engine.Settings.SaveFolder); OpenFolder(_engine.Settings.SaveFolder); break;
                case "connect": Toast("Connected to " + await _engine.ConnectAsync(Get("address"))); break;
                case "watch": _engine.Watched = List("ids"); break;
                case "mini": SetMini(m.GetProperty("on").GetBoolean()); break;
                case "miniHeight": if (_mini) PlaceMini(m.GetProperty("height").GetDouble()); break;
                case "pickAndSend":
                    using (var pick = new OpenFileDialog { Multiselect = true, Title = "Choose files to send" })
                        if (pick.ShowDialog(this) == DialogResult.OK) { var to = Get("id"); await Task.Run(() => _engine.Send(to, pick.FileNames)); }
                    break;
                case "prefer": _engine.Preferred = Get("kind") is { Length: > 0 } kind ? kind : null; break;
                case "speedTest": _engine.StartSpeedTest(List("peers")); break;
                case "stopSpeedTest": _engine.StopSpeedTest(); break;
                case "allowCable":
                    if (!await Firewall.AllowCable(Environment.ProcessPath!)) { Toast("Nothing was changed. Ferry still can't receive over the cable.", true); break; }
                    _engine.CableBlocked = await Task.Run(() => Firewall.BlocksCable(Environment.ProcessPath!));
                    if (_engine.CableBlocked) Toast("Another Windows Firewall rule is blocking Ferry. Remove it under \"Allow an app through firewall\".", true);
                    else Toast("Allowed on this PC. Do the same on the other PC.");
                    break;
                case "phoneList": await ListPhone(Get("id"), Get("path")); break;
                case "phoneCopy":
                    var (from, chosen) = (Get("id"), m.GetProperty("items").Deserialize<List<PhoneEntry>>(JsonSerializerOptions.Web)!);
                    try { await Task.Run(() => _engine.CopyFromPhone(from, chosen)); Post(new { type = "phoneCopying", error = "" }); }
                    catch (IOException e2) { Post(new { type = "phoneCopying", error = e2.Message }); }
                    break;
                case "removeDevice": _engine.RemoveDevice(Get("id")); break;
                case "forget": _engine.ForgetAddress(Get("address")); break;
                case "trust": _engine.SetTrusted(Get("id"), m.GetProperty("on").GetBoolean()); break;
                case "rename": var name = Names.Clean(Get("name")); _engine.UpdateSettings(s => s.DeviceName = name); break;
                case "theme": var theme = Get("theme") == "light" ? "light" : "dark"; _engine.UpdateSettings(s => s.Theme = theme); ApplyTheme(); break;
                case "saveFolder":
                    if (_engine.Busy) { Toast("Wait for current transfers to finish first.", true); break; }
                    using (var pick = new FolderBrowserDialog { Description = "Save received files in", UseDescriptionForTitle = true, SelectedPath = _engine.Settings.SaveFolder })
                        if (pick.ShowDialog(this) == DialogResult.OK) _engine.UpdateSettings(s => s.SaveFolder = pick.SelectedPath);
                    break;
                case "share": if (m.GetProperty("on").GetBoolean()) await _engine.StartShareAsync(); else await _engine.StopShareAsync(); break;
                case "copy": Clipboard.SetText(Get("text")); Toast("Link copied"); break;
            }
        }
        catch (FormatException error) { Toast(error.Message, true); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Net.Sockets.SocketException)
        { Toast("No device answered there. Check the address and that Ferry is open on the other PC.", true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExternalException or InvalidOperationException or KeyNotFoundException or JsonException)
        { Toast(error.Message, true); }
        PushState();
    }

    async Task Stage(string[] paths)
    {
        if (paths.Length > 0 && await Task.Run(() => _engine.Stage(paths)) == 0) Toast("There was nothing to send in that selection.", true);
    }

    static void OpenFolder(string? path)
    {
        if (path is not null && Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path } });
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_closing) return;
        if (e.CloseReason == CloseReason.UserClosing && _engine.Busy && MessageBox.Show(this,
                "Files are still being transferred. Close Ferry and stop them?", "Ferry", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        { e.Cancel = true; return; }
        e.Cancel = true;
        _closing = true;
        _tick.Stop();
        Hide();
        await Task.Run(async () => await _engine.DisposeAsync());
        BeginInvoke(Close);
    }

    // ---- Mini mode ----

    const int MiniWidth = 300, MiniMargin = 16;

    void SetMini(bool on)
    {
        if (on == _mini) return;
        if (on)
        {
            _fullState = WindowState == FormWindowState.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
            _fullBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _mini = true;
            WindowState = FormWindowState.Normal;
            MinimumSize = Size.Empty;
            MaximizeBox = false; // Otherwise double-clicking the header would fill the screen.
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            var area = Screen.FromRectangle(_fullBounds).WorkingArea;
            int width = LogicalToDeviceUnits(MiniWidth), margin = LogicalToDeviceUnits(MiniMargin);
            Bounds = new Rectangle(area.Right - width - margin, area.Top + margin, width, LogicalToDeviceUnits(200));
        }
        else
        {
            _mini = false;
            TopMost = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            Bounds = _fullBounds;
            MinimumSize = LogicalToDeviceUnits(new Size(520, 560));
            WindowState = _fullState;
        }
        ApplyTheme();
        _web.CoreWebView2.PostWebMessageAsJson(on ? """{"type":"mode","mini":true}""" : """{"type":"mode","mini":false}""");
    }

    /// <summary>Fits the widget to its content, keeping its top edge where it is and the whole of it on screen.</summary>
    void PlaceMini(double cssHeight)
    {
        var area = Screen.FromControl(this).WorkingArea;
        var wanted = (int)Math.Ceiling(Math.Clamp(cssHeight, 80, 4000) * _web.ZoomFactor * DeviceDpi / 96);
        var height = Math.Min(wanted, area.Height * 7 / 10);
        var top = Math.Max(area.Top, Math.Min(Top, area.Bottom - height));
        if (height != Height || top != Top) SetBounds(Left, top, Width, height);
    }

    // ---- Window chrome ----

    void ApplyTheme()
    {
        var dark = _engine.Settings.Theme != "light";
        var page = dark ? Color.FromArgb(5, 5, 6) : Color.FromArgb(230, 231, 234);
        BackColor = page;
        _web.DefaultBackgroundColor = page;
        int on = dark ? 1 : 0, caption = ColorTranslator.ToWin32(page);
        _ = DwmSetWindowAttribute(Handle, 20, ref on, 4);
        _ = DwmSetWindowAttribute(Handle, 35, ref caption, 4);
        int corners = _mini ? 2 : 0; // Windows rounds normal windows itself, but not borderless ones.
        _ = DwmSetWindowAttribute(Handle, 33, ref corners, 4);
    }

    void BringForward()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        SetMini(false);
        Activate();
        Flash();
    }

    void Flash()
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = Handle, Flags = 2 | 12, Count = uint.MaxValue };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
}
