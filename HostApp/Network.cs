using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CoSync.Host;

/// <summary>One way teammates can reach this PC.</summary>
public sealed record AddressOption(string Label, string Address)
{
    public override string ToString() => $"{Label}  ({Address})";
}

static class Network
{
    const string LanLabel = "Same home or office network";

    /// <summary>This PC's addresses, with VPNs first because they work from anywhere without exposing a port.</summary>
    public static List<AddressOption> Addresses()
    {
        var found = new List<(int rank, AddressOption option)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = nic.GetIPProperties();
            foreach (var ip in props.UnicastAddresses)
            {
                if (ip.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var text = ip.Address.ToString();
                if (text.StartsWith("169.254.")) continue;
                var name = nic.Name + " " + nic.Description;
                bool Is(string s) => name.Contains(s, StringComparison.OrdinalIgnoreCase);
                if (Is("Radmin")) found.Add((0, new("Radmin VPN", text)));
                else if (Is("Tailscale")) found.Add((1, new("Tailscale", text)));
                else if (Is("ZeroTier") || Is("Hamachi")) found.Add((1, new(nic.Name, text)));
                // Virtual switches (WSL, Hyper-V, VirtualBox) have no gateway and aren't reachable by anyone else.
                else if (props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) found.Add((2, new(LanLabel, text)));
            }
        }
        return found.OrderBy(f => f.rank).Select(f => f.option).ToList();
    }

    public static bool IsVpnLabel(string? label) => label != null && label != LanLabel;

    /// <summary>10.x, 172.16-31.x and 192.168.x: reachable only from the same network.</summary>
    public static bool IsPrivate(string address) =>
        System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        && ip.GetAddressBytes() is var b && (b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));

    /// <summary>Asks a public service which address this PC has on the internet. Only called when the user clicks the button.</summary>
    public static async Task<string> PublicAddressAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        var text = (await http.GetStringAsync("https://api.ipify.org")).Trim();
        return System.Net.IPAddress.TryParse(text, out _) ? text : throw new HttpRequestException("Unexpected reply.");
    }

    static string RuleName(int port) => $"CoSync {port}";

    public static async Task<bool> FirewallRuleExistsAsync(int port)
    {
        using var p = Process.Start(new ProcessStartInfo("netsh", ["advfirewall", "firewall", "show", "rule", $"name={RuleName(port)}"])
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
        })!;
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode == 0;
    }

    /// <summary>Windows asks for administrator approval. Returns false if the user declines.</summary>
    public static async Task<bool> AddFirewallRuleAsync(int port)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("netsh",
                $"advfirewall firewall add rule name=\"{RuleName(port)}\" dir=in action=allow protocol=TCP localport={port}")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            })!;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
