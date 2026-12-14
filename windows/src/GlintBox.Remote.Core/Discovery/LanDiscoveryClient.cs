using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GlintBox.Remote.Core.Models;

namespace GlintBox.Remote.Core.Discovery;

public static class LanDiscoveryClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<List<LanHostAnnouncement>> ScanAsync(
        int discoveryPort = LanDiscoveryResponder.DefaultDiscoveryPort,
        string? excludeHostId = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, LanHostAnnouncement>(StringComparer.OrdinalIgnoreCase);
        var duration = timeout ?? TimeSpan.FromMilliseconds(1800);
        var probeBytes = Encoding.UTF8.GetBytes(LanDiscoveryResponder.DiscoverProbePrefix);
        var broadcastTargets = CollectBroadcastEndpoints(discoveryPort);

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.ReceiveTimeout = 300;

        foreach (var ep in broadcastTargets)
        {
            try
            {
                await udp.SendAsync(probeBytes, probeBytes.Length, ep).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var deadline = DateTimeOffset.UtcNow.Add(duration);
        var resentHalfway = false;
        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            var remainingMs = (int)Math.Max(50, Math.Min(350, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds));
            try
            {
                using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recvCts.CancelAfter(remainingMs);
                var packet = await udp.ReceiveAsync(recvCts.Token).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(packet.Buffer).Trim();
                var item = JsonSerializer.Deserialize<LanHostAnnouncement>(text, JsonOpts);
                if (item is null || string.IsNullOrWhiteSpace(item.HostId) || item.FingerprintSha256.Length != 64)
                {
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(excludeHostId) &&
                    string.Equals(item.HostId, excludeHostId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var senderIp = packet.RemoteEndPoint.Address.ToString();
                var mergedIps = new[] { senderIp }
                    .Concat(item.LanIps ?? new List<string>())
                    .Where(ip => !string.IsNullOrWhiteSpace(ip))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                results[item.HostId] = new LanHostAnnouncement
                {
                    Version = item.Version,
                    HostId = item.HostId.Trim(),
                    HostName = string.IsNullOrWhiteSpace(item.HostName) ? "Windows 电脑" : item.HostName.Trim(),
                    Port = item.Port is >= 1 and <= 65535 ? item.Port : 19789,
                    FingerprintSha256 = item.FingerprintSha256.Trim().ToUpperInvariant(),
                    LanIps = mergedIps
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (!resentHalfway && results.Count == 0 && (deadline - DateTimeOffset.UtcNow) < duration / 2)
                {
                    resentHalfway = true;
                    foreach (var ep in broadcastTargets)
                    {
                        try { await udp.SendAsync(probeBytes, probeBytes.Length, ep).ConfigureAwait(false); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        return results.Values
            .OrderBy(x => x.HostName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<IPEndPoint> CollectBroadcastEndpoints(int port)
    {
        var list = new List<IPEndPoint> { new(IPAddress.Broadcast, port) };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    var ipBytes = ua.Address.GetAddressBytes();
                    var maskBytes = ua.IPv4Mask.GetAddressBytes();
                    if (ipBytes.Length != 4 || maskBytes.Length != 4) continue;
                    var bcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        bcast[i] = (byte)(ipBytes[i] | (maskBytes[i] ^ 0xFF));
                    }
                    var addr = new IPAddress(bcast);
                    if (!list.Any(e => e.Address.Equals(addr)))
                    {
                        list.Add(new IPEndPoint(addr, port));
                    }
                }
            }
        }
        catch
        {
        }
        return list;
    }
}
