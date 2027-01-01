using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ferry.App;

/// <summary>
/// Windows files a direct cable under "Public" networks, because no router identifies it. Allowing Ferry on
/// private networks only, which is what the Windows prompt suggests, therefore blocks cables without any message.
/// </summary>
static class Firewall
{
    const int Public = 4, Inbound = 1, Allow = 1, Tcp = 6, Udp = 17, AnyProtocol = 256;
    /// <summary>Addresses used on a cable with no router. Nothing beyond the cable can have one.</summary>
    const string CableAddresses = "169.254.0.0/16";

    /// <summary>Whether the firewall stops this program from receiving over a direct cable. Takes a moment; don't call from the window.</summary>
    public static bool BlocksCable(string program)
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;
            if ((policy.CurrentProfileTypes & Public) == 0 || !policy.FirewallEnabled[Public]) return false;
            bool tcp = false, udp = false;
            foreach (dynamic rule in policy.Rules)
            {
                if (!string.Equals(rule.ApplicationName as string, program, StringComparison.OrdinalIgnoreCase)) continue;
                if (!rule.Enabled || rule.Direction != Inbound || (rule.Profiles & Public) == 0) continue;
                if (rule.Action != Allow) return true; // A block rule beats every allow rule.
                string from = rule.RemoteAddresses ?? "*";
                if (from != "*" && !from.Contains("169.254.") && !from.Contains("LocalSubnet", StringComparison.OrdinalIgnoreCase)) continue;
                int protocol = rule.Protocol;
                tcp |= protocol is Tcp or AnyProtocol;
                udp |= protocol is Udp or AnyProtocol;
            }
            return !(tcp && udp);
        }
        catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false; // Can't tell, so don't raise a false alarm.
        }
    }

    /// <summary>Asks Windows, through its administrator prompt, to let this program receive from cable addresses only. False if refused.</summary>
    public static async Task<bool> AllowCable(string program)
    {
        try
        {
            using var netsh = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
            {
                Arguments = $"advfirewall firewall add rule name=\"Ferry direct cable\" dir=in action=allow program=\"{program}\" remoteip={CableAddresses} profile=any enable=yes",
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (netsh is null) return false;
            await netsh.WaitForExitAsync();
            return netsh.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }
}
