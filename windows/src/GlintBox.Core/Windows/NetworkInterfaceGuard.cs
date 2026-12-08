using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace GlintBox.Core.Windows;

public static class NetworkInterfaceGuard
{
    private static readonly string[] VirtualAdapterKeywords =
    {
        "glintboxtun",
        "wintun",
        "mihomo",
        "clash",
        "meta tunnel",
        "sing-tun",
        "v2rayn",
        "flclash",
        "nekoray",
        "hiddify",
        "wireguard",
        "tailscale",
        "zerotier",
        "tap-windows",
        "utun",
        "bluetooth",
        "personal area network"
    };

    private static readonly string[] CompetingTunKeywords =
    {
        "mihomo",
        "meta tunnel",
        "clash",
        "wintun",
        "sing-tun",
        "v2rayn",
        "flclash",
        "nekoray",
        "hiddify",
        "sing-box"
    };

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern uint DnsFlushResolverCache();

    public static void FlushDnsCache()
    {
        try
        {
            _ = DnsFlushResolverCache();
        }
        catch
        {
        }
    }

    public static bool IsVirtualOrTunAdapter(NetworkInterface ni)
    {
        return IsVirtualOrTunAdapter(ni.Name, ni.Description, ni.NetworkInterfaceType);
    }

    public static bool IsVirtualOrTunAdapter(string? name, string? description, NetworkInterfaceType type = NetworkInterfaceType.Ethernet)
    {
        if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
        {
            return true;
        }

        var combined = $"{name} {description}";
        foreach (var kw in VirtualAdapterKeywords)
        {
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static List<string> DetectCompetingTunAdapters()
    {
        var result = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (string.Equals(ni.Name, "GlintBoxTun", StringComparison.OrdinalIgnoreCase)) continue;

                var combined = $"{ni.Name} {ni.Description}";
                var matchesSignature = false;
                foreach (var kw in CompetingTunKeywords)
                {
                    if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        matchesSignature = true;
                        break;
                    }
                }
                if (!matchesSignature) continue;

                var hasIpv4 = false;
                try
                {
                    hasIpv4 = ni.GetIPProperties().UnicastAddresses
                        .Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                }
                catch
                {
                }

                if (hasIpv4)
                {
                    result.Add($"{ni.Name} ({ni.Description})");
                }
            }
        }
        catch
        {
        }

        return result;
    }

    public static string CapturePhysicalNetworkFingerprint()
    {
        try
        {
            var entries = new List<string>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (IsVirtualOrTunAdapter(ni)) continue;

                var props = ni.GetIPProperties();
                var addrs = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString())
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToList();

                var gws = props.GatewayAddresses
                    .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(g => g.Address.ToString())
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToList();

                entries.Add($"{ni.Id}:ips=[{string.Join(",", addrs)}]:gws=[{string.Join(",", gws)}]");
            }

            entries.Sort(StringComparer.Ordinal);
            return string.Join("|", entries);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string DescribeActivePhysicalAdapters()
    {
        try
        {
            var items = new List<string>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (IsVirtualOrTunAdapter(ni)) continue;

                var ipv4s = ni.GetIPProperties().UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString())
                    .ToList();

                items.Add(ipv4s.Count > 0 ? $"{ni.Name}({string.Join("/", ipv4s)})" : ni.Name);
            }

            return items.Count > 0 ? string.Join(", ", items) : "无活跃物理网卡";
        }
        catch
        {
            return "未知物理网卡";
        }
    }

    public static int CleanupOrphanedSingBoxProcesses(string expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(expectedExePath)) return 0;

        string normalizedTarget;
        try
        {
            normalizedTarget = Path.GetFullPath(expectedExePath);
        }
        catch
        {
            return 0;
        }

        var cleaned = 0;
        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName("sing-box");
        }
        catch
        {
            return 0;
        }

        foreach (var proc in procs)
        {
            try
            {
                string? procPath = null;
                try
                {
                    procPath = proc.MainModule?.FileName;
                }
                catch
                {
                }

                if (string.IsNullOrWhiteSpace(procPath)) continue;
                if (!string.Equals(Path.GetFullPath(procPath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!proc.HasExited)
                {
                    if (GlintBox.Core.Runtime.SingBoxProcessManager.TrySendGracefulCtrlC(proc))
                    {
                        proc.WaitForExit(3000);
                    }
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                    cleaned++;
                }
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
            }
        }

        return cleaned;
    }
}
