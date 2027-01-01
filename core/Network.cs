using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ferry.Core;

/// <summary>One address on one active adapter. Speed is a realistic estimate in bits per second, 0 if unknown.</summary>
public sealed record LocalAddress(IPAddress Address, IPAddress Mask, int Index, string Kind, long Speed, bool HasGateway)
{
    public bool Contains(IPAddress other)
    {
        byte[] a = Address.GetAddressBytes(), m = Mask.GetAddressBytes(), b = other.GetAddressBytes();
        return b.Length == 4 && Enumerable.Range(0, 4).All(i => (a[i] & m[i]) == (b[i] & m[i]));
    }

    public IPAddress Broadcast
    {
        get
        {
            byte[] a = Address.GetAddressBytes(), m = Mask.GetAddressBytes();
            return new IPAddress([.. a.Select((x, i) => (byte)(x | ~m[i]))]);
        }
    }
}

/// <summary>A way to reach a device. Local is the address to send from, when the exact adapter is known.</summary>
sealed record Route(IPEndPoint End, IPAddress? Local, int Index, string Kind, long Speed, bool Tested);

public static class Network
{
    /// <summary>IPv4 addresses of active adapters, the main network first.</summary>
    public static List<LocalAddress> Local()
    {
        var found = new List<LocalAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                var props = nic.GetIPProperties();
                var index = props.GetIPv4Properties().Index;
                var gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var ip in props.UnicastAddresses)
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var kind = KindOf(nic.NetworkInterfaceType, nic.Description, ip.Address);
                        found.Add(new(ip.Address, ip.IPv4Mask, index, kind, Estimate(kind, nic.Speed), gateway));
                    }
            }
            catch (NetworkInformationException) { }
        }
        return [.. found.OrderByDescending(a => a.HasGateway).ThenByDescending(a => a.Speed)];
    }

    internal static string KindOf(NetworkInterfaceType type, string description, IPAddress ip)
    {
        bool Has(params string[] words) => words.Any(w => description.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Has("Thunderbolt", "USB4")) return "Thunderbolt";
        if (Has("Bluetooth")) return "Bluetooth";
        // Before the virtual check: Windows' own hotspot is called "Wi-Fi Direct Virtual Adapter".
        if (type == NetworkInterfaceType.Wireless80211) return "Wi-Fi";
        if (type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
            || Has("Virtual", "VPN", "Hyper-V", "VMware", "TAP-", "Tunnel", "WireGuard", "Tailscale")) return "Virtual network";
        return IsCableAddress(ip) ? "Direct cable" : "Ethernet";
    }

    /// <summary>169.254.x.x addresses appear when two PCs are cabled together with no router.</summary>
    public static bool IsCableAddress(IPAddress ip) => ip.GetAddressBytes() is [169, 254, _, _];

    /// <summary>Wi-Fi moves about half its advertised rate. Virtual adapters advertise made-up rates, so they rank last.</summary>
    internal static long Estimate(string kind, long advertised) => kind switch
    {
        "Virtual network" => 0,
        "Wi-Fi" => Math.Max(0, advertised) / 2,
        _ => Math.Max(0, advertised),
    };
}
