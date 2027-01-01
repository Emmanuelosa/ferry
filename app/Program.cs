using Ferry.Core;
using Microsoft.Web.WebView2.Core;

namespace Ferry.App;

static class Program
{
    /// <summary>Options: --data FOLDER keeps settings somewhere else (and allows a second copy); --port N.</summary>
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
        var data = Path.GetFullPath(Option("--data") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ferry"));
        var port = int.TryParse(Option("--port"), out var p) && p is > 0 and < 65536 ? p : Engine.DefaultPort;

        // One copy per data folder; a second launch brings the first one forward.
        var key = "Ferry-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(data.ToLowerInvariant())))[..16];
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, key, out var first);
        if (!first) { show.Set(); return; }

        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show("Ferry needs the Microsoft Edge WebView2 Runtime, which is missing on this PC.\n\n" +
                "Search for \"WebView2 Runtime\" on microsoft.com, install it, then open Ferry again.", "Ferry");
            return;
        }
        try { Application.Run(new MainWindow(new Engine(data, port), data, show)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { MessageBox.Show("Ferry couldn't open its settings folder:\n" + data + "\n\n" + e.Message, "Ferry"); }
    }
}
