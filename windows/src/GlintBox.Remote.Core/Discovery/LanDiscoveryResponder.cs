using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GlintBox.Remote.Core.Models;

namespace GlintBox.Remote.Core.Discovery;

public sealed class LanDiscoveryResponder : IDisposable
{
    public const int DefaultDiscoveryPort = 19788;
    public const string DiscoverProbePrefix = "GLINTBOX_RD_DISCOVER_V1";
    private const string MdnsServiceType = "_glintbox-rd._tcp.local.";
    private static readonly IPAddress MdnsGroup = IPAddress.Parse("224.0.0.251");

    private static readonly string[] IgnoredAdapterKeywords =
    {
        "glintboxtun", "wintun", "sing-tun", "utun", "wireguard", "tailscale",
        "zerotier", "bluetooth", "personal area network", "vethernet", "vmware", "virtualbox"
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _hostId;
    private readonly string _hostName;
    private readonly string _fingerprintSha256;
    private readonly int _listenPort;
    private readonly int _discoveryPort;

    private CancellationTokenSource? _cts;
    private UdpClient? _udpResponder;
    private UdpClient? _mdnsResponder;
    private Task? _udpTask;
    private Task? _mdnsTask;

    public LanDiscoveryResponder(string hostId, string hostName, string fingerprintSha256, int listenPort, int discoveryPort = DefaultDiscoveryPort)
    {
        _hostId = hostId;
        _hostName = hostName;
        _fingerprintSha256 = fingerprintSha256;
        _listenPort = listenPort;
        _discoveryPort = discoveryPort;
    }

    public static List<string> GetLanIpv4Addresses()
    {
        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = $"{ni.Name} {ni.Description}";
                if (IgnoredAdapterKeywords.Any(kw => desc.Contains(kw, StringComparison.OrdinalIgnoreCase))) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    // Skip link-local 169.254.x.x and CGNAT 100.64.0.0/10
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) continue;
                    ips.Add(ua.Address.ToString());
                }
            }
        }
        catch
        {
        }
        return ips.Distinct(StringComparer.Ordinal).ToList();
    }

    public static List<string> GetGlobalIpv6Addresses()
    {
        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = $"{ni.Name} {ni.Description}";
                if (IgnoredAdapterKeywords.Any(kw => desc.Contains(kw, StringComparison.OrdinalIgnoreCase))) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                    var addr = ua.Address;
                    if (addr.IsIPv4MappedToIPv6 ||
                        addr.IsIPv6LinkLocal ||
                        addr.IsIPv6SiteLocal ||
                        addr.IsIPv6Multicast ||
                        addr.IsIPv6Teredo ||
                        IPAddress.IsLoopback(addr))
                    {
                        continue;
                    }

                    var bytes = addr.GetAddressBytes();
                    // Global Unicast 2000::/3, excluding ULA fc00::/7 and 6to4 2002::/16
                    if ((bytes[0] & 0xE0) != 0x20) continue;
                    if ((bytes[0] & 0xFE) == 0xFC) continue;
                    if (bytes[0] == 0x20 && bytes[1] == 0x02) continue;

                    var clean = new IPAddress(bytes); // Strips any scope id
                    ips.Add(clean.ToString());
                }
            }
        }
        catch
        {
        }
        return ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        TryStartUdpResponder(ct);
        TryStartMdnsResponder(ct);
    }

    private void TryStartUdpResponder(CancellationToken ct)
    {
        try
        {
            _udpResponder = new UdpClient(AddressFamily.InterNetwork);
            _udpResponder.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udpResponder.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
            _udpResponder.EnableBroadcast = true;
            _udpTask = Task.Run(() => RunUdpLoopAsync(ct), ct);
        }
        catch
        {
        }
    }

    private void TryStartMdnsResponder(CancellationToken ct)
    {
        try
        {
            _mdnsResponder = new UdpClient(AddressFamily.InterNetwork);
            _mdnsResponder.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _mdnsResponder.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
            _mdnsResponder.JoinMulticastGroup(MdnsGroup);
            _mdnsTask = Task.Run(() => RunMdnsLoopAsync(ct), ct);
        }
        catch
        {
        }
    }

    private async Task RunUdpLoopAsync(CancellationToken ct)
    {
        if (_udpResponder is null) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await _udpResponder.ReceiveAsync(ct).ConfigureAwait(false);
                var msg = Encoding.UTF8.GetString(res.Buffer).Trim();
                if (!msg.StartsWith(DiscoverProbePrefix, StringComparison.Ordinal)) continue;

                var announcement = new LanHostAnnouncement
                {
                    Version = 1,
                    HostId = _hostId,
                    HostName = _hostName,
                    Port = _listenPort,
                    FingerprintSha256 = _fingerprintSha256,
                    LanIps = GetLanIpv4Addresses()
                };
                var json = JsonSerializer.SerializeToUtf8Bytes(announcement, JsonOpts);
                await _udpResponder.SendAsync(json, res.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private async Task RunMdnsLoopAsync(CancellationToken ct)
    {
        if (_mdnsResponder is null) return;
        var mdnsEndpoint = new IPEndPoint(MdnsGroup, 5353);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await _mdnsResponder.ReceiveAsync(ct).ConfigureAwait(false);
                if (!IsQueryForOurService(res.Buffer)) continue;

                var responsePacket = BuildMdnsResponse();
                if (responsePacket is not null)
                {
                    await _mdnsResponder.SendAsync(responsePacket, mdnsEndpoint, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    internal static bool IsQueryForOurService(byte[] packet)
    {
        if (packet.Length < 12) return false;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2, 2));
        if ((flags & 0x8000) != 0) return false; // only queries

        var text = Encoding.ASCII.GetString(packet);
        return text.Contains("_glintbox-rd", StringComparison.OrdinalIgnoreCase);
    }

    public byte[]? BuildMdnsResponse()
    {
        var ips = GetLanIpv4Addresses();
        if (ips.Count == 0) return null;

        var safeHostLabel = $"GlintBox-{_hostId}".ToLowerInvariant();
        var instanceFqdn = $"{safeHostLabel}.{MdnsServiceType}";
        var hostTargetFqdn = $"{safeHostLabel}.local.";

        using var ms = new MemoryStream();
        WriteUInt16(ms, 0);      // ID = 0 for mDNS
        WriteUInt16(ms, 0x8400); // Standard query response, authoritative
        WriteUInt16(ms, 0);      // QDCOUNT

        var answerCount = (ushort)(3 + ips.Count);
        WriteUInt16(ms, answerCount); // ANCOUNT
        WriteUInt16(ms, 0);           // NSCOUNT
        WriteUInt16(ms, 0);           // ARCOUNT

        // PTR: _glintbox-rd._tcp.local. -> GlintBox-<id>._glintbox-rd._tcp.local.
        WritePtrRecord(ms, MdnsServiceType, instanceFqdn, ttl: 120);

        // SRV: instance -> hostTargetFqdn:port
        WriteSrvRecord(ms, instanceFqdn, (ushort)_listenPort, hostTargetFqdn, ttl: 120);

        // TXT: hostId, fp, hostName
        WriteTxtRecord(ms, instanceFqdn, new[]
        {
            $"hostId={_hostId}",
            $"fp={_fingerprintSha256}",
            $"hostName={_hostName}"
        }, ttl: 120);

        // A records
        foreach (var ipStr in ips)
        {
            if (IPAddress.TryParse(ipStr, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            {
                WriteARecord(ms, hostTargetFqdn, ip, ttl: 120);
            }
        }

        return ms.ToArray();
    }

    private static void WritePtrRecord(Stream ms, string name, string ptrTarget, uint ttl)
    {
        WriteDnsName(ms, name);
        WriteUInt16(ms, 12); // PTR
        WriteUInt16(ms, 1);  // IN
        WriteUInt32(ms, ttl);
        using var rdata = new MemoryStream();
        WriteDnsName(rdata, ptrTarget);
        WriteUInt16(ms, (ushort)rdata.Length);
        rdata.WriteTo(ms);
    }

    private static void WriteSrvRecord(Stream ms, string name, ushort port, string target, uint ttl)
    {
        WriteDnsName(ms, name);
        WriteUInt16(ms, 33); // SRV
        WriteUInt16(ms, 1);
        WriteUInt32(ms, ttl);
        using var rdata = new MemoryStream();
        WriteUInt16(rdata, 0); // priority
        WriteUInt16(rdata, 0); // weight
        WriteUInt16(rdata, port);
        WriteDnsName(rdata, target);
        WriteUInt16(ms, (ushort)rdata.Length);
        rdata.WriteTo(ms);
    }

    private static void WriteTxtRecord(Stream ms, string name, IEnumerable<string> entries, uint ttl)
    {
        WriteDnsName(ms, name);
        WriteUInt16(ms, 16); // TXT
        WriteUInt16(ms, 1);
        WriteUInt32(ms, ttl);
        using var rdata = new MemoryStream();
        foreach (var entry in entries)
        {
            var b = Encoding.UTF8.GetBytes(entry);
            var len = (byte)Math.Min(b.Length, 255);
            rdata.WriteByte(len);
            rdata.Write(b, 0, len);
        }
        WriteUInt16(ms, (ushort)rdata.Length);
        rdata.WriteTo(ms);
    }

    private static void WriteARecord(Stream ms, string name, IPAddress ip, uint ttl)
    {
        WriteDnsName(ms, name);
        WriteUInt16(ms, 1); // A
        WriteUInt16(ms, 1);
        WriteUInt32(ms, ttl);
        var b = ip.GetAddressBytes();
        WriteUInt16(ms, (ushort)b.Length);
        ms.Write(b, 0, b.Length);
    }

    private static void WriteDnsName(Stream ms, string fqdn)
    {
        foreach (var label in fqdn.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            var len = (byte)Math.Min(bytes.Length, 63);
            ms.WriteByte(len);
            ms.Write(bytes, 0, len);
        }
        ms.WriteByte(0);
    }

    private static void WriteUInt16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udpResponder?.Dispose(); } catch { }
        try { _mdnsResponder?.Dispose(); } catch { }
        _cts?.Dispose();
        _cts = null;
    }
}
