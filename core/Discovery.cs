using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Ferry.Core;

/// <summary>Announces this device on every adapter and listens for others. Works over routers, switches and a bare cable.</summary>
sealed class Discovery(string id, Func<string> name, Func<int> port, Action<string, string, IPAddress, int, long, int> seen, int udpPort) : IDisposable
{
    sealed record Beacon(string App, int V, string Id, string Name, int Port, long Speed = 0);

    static readonly IPAddress Group = IPAddress.Parse("239.77.48.19");
    readonly CancellationTokenSource _stop = new();
    readonly HashSet<IPAddress> _joined = [];
    Socket? _listener;

    public void Start()
    {
        _ = Task.Run(AnnounceLoop);
        _ = Task.Run(ListenLoop);
    }

    async Task AnnounceLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            foreach (var local in Network.Local())
            {
                // Each adapter announces its own speed, so the other side can work out the slower end of the path.
                var data = JsonSerializer.SerializeToUtf8Bytes(new Beacon("ferry", 1, id, name(), port(), local.Speed), JsonSerializerOptions.Web);
                try
                {
                    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
                    socket.Bind(new IPEndPoint(local.Address, 0));
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.Address.GetAddressBytes());
                    socket.SendTo(data, new IPEndPoint(Group, udpPort));
                    socket.SendTo(data, new IPEndPoint(local.Broadcast, udpPort));
                }
                catch (SocketException) { /* This adapter can't send right now; the next round tries again. */ }
                Join(local.Address);
            }
            try { await Task.Delay(3000, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    void Join(IPAddress local)
    {
        if (_listener is not { } socket) return;
        lock (_joined)
        {
            if (_joined.Contains(local)) return;
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, local));
                _joined.Add(local);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }
    }

    async Task ListenLoop()
    {
        var buffer = new byte[2048];
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                // Tells us which of our adapters each announcement arrived on.
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                socket.Bind(new IPEndPoint(IPAddress.Any, udpPort));
                lock (_joined) _joined.Clear();
                _listener = socket;
                foreach (var local in Network.Local()) Join(local.Address);
                while (true)
                {
                    var got = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                    Read(buffer.AsSpan(0, got.ReceivedBytes), ((IPEndPoint)got.RemoteEndPoint).Address, got.PacketInformation.Interface);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                _listener = null;
                try { await Task.Delay(2000, _stop.Token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    void Read(ReadOnlySpan<byte> data, IPAddress from, int adapter)
    {
        try
        {
            var b = JsonSerializer.Deserialize<Beacon>(data, JsonSerializerOptions.Web);
            if (b is { App: "ferry", V: 1, Id.Length: 64, Port: > 0 and < 65536 } && b.Id != id && b.Id.All(char.IsAsciiHexDigitLower))
                seen(b.Id, Names.Clean(b.Name), from, b.Port, Math.Max(0, b.Speed), adapter);
        }
        catch (JsonException) { }
    }

    public void Dispose() => _stop.Cancel();
}
