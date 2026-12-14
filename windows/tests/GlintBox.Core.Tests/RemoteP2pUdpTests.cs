using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using GlintBox.RelayServer;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Protocol;
using GlintBox.Remote.Core.Relay;
using GlintBox.Remote.Core.Security;

namespace GlintBox.Core.Tests;

public class RemoteP2pUdpTests
{
    private const string RelayTestSecret = "glintbox_p2p_test_secret_123456";

    [Fact]
    public void GlintUdpProtocol_ComputeConnIdAndHeaderRoundTrip_MatchesCrossPlatformSpec()
    {
        // SHA-256("abc") = ba7816bf ... -> high-bit uint32 verifies unsigned endian match with Kotlin
        var connId = GlintUdpProtocol.ComputeConnId("abc");
        Assert.Equal(0xBA7816BFu, connId);

        var payload = "hello-glint-udp"u8.ToArray();
        var pkt = GlintUdpProtocol.BuildPacket(
            GlintUdpProtocol.TypeData,
            connId,
            seq: 42,
            ack: 40,
            sackMask: 0x80000005u,
            recvWin: 500,
            payload);

        Assert.Equal(GlintUdpProtocol.HeaderSize + payload.Length, pkt.Length);
        Assert.Equal(GlintUdpProtocol.Magic0, pkt[0]);
        Assert.Equal(GlintUdpProtocol.Magic1, pkt[1]);

        Assert.True(GlintUdpProtocol.TryParseHeader(
            pkt,
            out var type,
            out var parsedConnId,
            out var seq,
            out var ack,
            out var sack,
            out var rwin,
            out var plen));

        Assert.Equal(GlintUdpProtocol.TypeData, type);
        Assert.Equal(connId, parsedConnId);
        Assert.Equal(42u, seq);
        Assert.Equal(40u, ack);
        Assert.Equal(0x80000005u, sack);
        Assert.Equal((ushort)500, rwin);
        Assert.Equal((ushort)payload.Length, plen);
        Assert.Equal(payload, pkt.AsSpan(GlintUdpProtocol.HeaderSize, plen).ToArray());
    }

    [Fact]
    public async Task GlintUdpTunnel_HandlesPacketLossReorderingAndSackRetransmission()
    {
        var connId = GlintUdpProtocol.ComputeConnId("lossy-reorder-512kb");
        GlintUdpTunnel? tunnelA = null;
        GlintUdpTunnel? tunnelB = null;
        var rng = new Random(20261213);
        var rngLock = new object();
        var dataSeqDropRemaining = new ConcurrentDictionary<uint, int>();
        // Force deterministic early drops on seq 2, 3, 4 on first send so SACK + Fast Retransmit exercise heavily
        dataSeqDropRemaining[2] = 1;
        dataSeqDropRemaining[3] = 1;
        dataSeqDropRemaining[4] = 1;

        void Deliver(byte[] pkt, int len, GlintUdpTunnel? target, bool applyChaos)
        {
            if (target is null || target.IsClosed) return;
            var copy = pkt.AsSpan(0, len).ToArray();
            if (applyChaos && GlintUdpProtocol.TryParseHeader(copy, out var type, out _, out var seq, out _, out _, out _, out _))
            {
                if (type == GlintUdpProtocol.TypeData &&
                    dataSeqDropRemaining.TryGetValue(seq, out var cnt) &&
                    cnt > 0 &&
                    dataSeqDropRemaining.TryUpdate(seq, cnt - 1, cnt))
                {
                    return;
                }

                int roll;
                int jitterMs;
                lock (rngLock)
                {
                    roll = rng.Next(100);
                    jitterMs = rng.Next(1, 18);
                }

                // ~12% random packet loss on both DATA and ACK packets
                if (type is GlintUdpProtocol.TypeData or GlintUdpProtocol.TypeAck && roll < 12)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    await Task.Delay(jitterMs).ConfigureAwait(false);
                    target.OnDatagramReceived(copy);
                });
                return;
            }

            _ = Task.Run(() => target.OnDatagramReceived(copy));
        }

        tunnelA = new GlintUdpTunnel(connId, (pkt, len) =>
        {
            Deliver(pkt, len, tunnelB, applyChaos: true);
            return ValueTask.CompletedTask;
        });

        tunnelB = new GlintUdpTunnel(connId, (pkt, len) =>
        {
            Deliver(pkt, len, tunnelA, applyChaos: true);
            return ValueTask.CompletedTask;
        });

        using var streamA = new GlintUdpStream(tunnelA);
        using var streamB = new GlintUdpStream(tunnelB);

        // 512 KB random payload A -> B + 8 KB echo B -> A
        var payload = new byte[512 * 1024];
        new Random(998877).NextBytes(payload);
        var echo = new byte[8192];
        new Random(445566).NextBytes(echo);

        var received = new byte[payload.Length];
        var receivedEcho = new byte[echo.Length];

        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var sendTask = Task.Run(async () =>
        {
            await streamA.WriteAsync(payload, testCts.Token).ConfigureAwait(false);
        });

        var recvTask = Task.Run(async () =>
        {
            var offset = 0;
            while (offset < received.Length)
            {
                var n = await streamB.ReadAsync(received.AsMemory(offset, received.Length - offset), testCts.Token).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException("Unexpected EOF reading 512KB");
                offset += n;
            }
            await streamB.WriteAsync(echo, testCts.Token).ConfigureAwait(false);
        });

        var echoRecvTask = Task.Run(async () =>
        {
            var offset = 0;
            while (offset < receivedEcho.Length)
            {
                var n = await streamA.ReadAsync(receivedEcho.AsMemory(offset, receivedEcho.Length - offset), testCts.Token).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException("Unexpected EOF reading echo");
                offset += n;
            }
        });

        await Task.WhenAll(sendTask, recvTask, echoRecvTask);

        Assert.Equal(SHA256.HashData(payload), SHA256.HashData(received));
        Assert.Equal(SHA256.HashData(echo), SHA256.HashData(receivedEcho));
        Assert.True(tunnelA.Retransmits > 0, "Expected Fast Retransmit / RTO activity under loss");
    }

    [Fact]
    public async Task RelayServerEngine_UdpHolePunchingAndTls13DirectP2p_ZeroBytesRelayed()
    {
        var hostDir = Path.Combine(Path.GetTempPath(), $"gb_p2p_host_{Guid.NewGuid():N}");
        var clientDir = Path.Combine(Path.GetTempPath(), $"gb_p2p_client_{Guid.NewGuid():N}");
        try
        {
            using var hostStore = new RemoteIdentityStore(hostDir);
            using var clientStore = new RemoteIdentityStore(clientDir);

            await using var server = new RelayServerEngine(new RelayServerOptions
            {
                ListenIp = "127.0.0.1",
                TcpPort = 0,
                UdpPort = 0,
                EnableUdpReflector = true,
                AccessToken = RelayTestSecret,
                PendingTunnelTtl = TimeSpan.FromSeconds(15),
                HostHeartbeatTimeout = TimeSpan.FromSeconds(15),
                Quiet = true
            });
            server.Start();

            var serverAddr = $"127.0.0.1:{server.BoundTcpPort}";

            // Host keeps a single UDP socket for STUN probe -> UDP hole punch -> GlintUdpTunnel!
            using var hostUdp = new UdpClient(AddressFamily.InterNetwork);
            var hostUdpEp = await RelayWireClient.ProbeUdpOnSocketAsync(hostUdp, serverAddr, server.BoundUdpPort);
            Assert.NotNull(hostUdpEp);

            using var hostCtrl = await RelayWireClient.ConnectAndReadHelloAsync(serverAddr, TimeSpan.FromSeconds(5));
            await hostCtrl.WriteJsonAsync(new
            {
                type = "register_host",
                hostId = hostStore.HostId,
                hostName = "HostPC-P2P",
                certFingerprintSha256 = hostStore.CertFingerprintSha256,
                publicKeySpkiBase64 = hostStore.GetHostPublicKeySpkiBase64(),
                listenPort = 19789,
                lanIps = new[] { "192.168.50.10" },
                publicIpv6s = Array.Empty<string>(),
                udpEndpoint = hostUdpEp,
                hostSignatureBase64 = Convert.ToBase64String(hostStore.SignWithHostKeyDer(
                    RelayWireClient.BuildHostRegistrationPayloadBytes(hostCtrl.Hello.Nonce, hostStore.HostId))),
                authMac = RelayWireClient.ComputeAuthMacBase64(RelayTestSecret, hostCtrl.Hello.Nonce, "register_host", hostStore.HostId)
            });

            using var regDoc = await hostCtrl.ReadJsonAsync();
            Assert.NotNull(regDoc);
            Assert.Equal("registered", regDoc!.RootElement.GetProperty("type").GetString());

            // Client probes its UDP socket and requests P2P connection
            using var clientUdp = new UdpClient(AddressFamily.InterNetwork);
            var clientUdpEp = await RelayWireClient.ProbeUdpOnSocketAsync(clientUdp, serverAddr, server.BoundUdpPort);
            Assert.NotNull(clientUdpEp);

            var incomingTask = hostCtrl.ReadJsonAsync();
            var reqTask = RelayWireClient.RequestConnectAsync(
                serverAddr,
                RelayTestSecret,
                clientStore.HostId,
                "Client-P2P",
                hostStore.HostId,
                clientUdpEndpoint: clientUdpEp);

            await Task.WhenAll(incomingTask, reqTask);

            using var incomingDoc = await incomingTask;
            var connectReady = await reqTask;

            Assert.True(connectReady.Ok);
            Assert.True(connectReady.P2pEnabled);
            Assert.Equal(hostUdpEp, connectReady.HostUdpEndpoint);
            Assert.False(string.IsNullOrWhiteSpace(connectReady.PunchCookie));

            Assert.NotNull(incomingDoc);
            var incRoot = incomingDoc!.RootElement;
            Assert.Equal("incoming_connect", incRoot.GetProperty("type").GetString());
            Assert.True(incRoot.GetProperty("p2pEnabled").GetBoolean());
            Assert.Equal(clientUdpEp, incRoot.GetProperty("clientUdpEndpoint").GetString());
            Assert.Equal(connectReady.PunchCookie, incRoot.GetProperty("punchCookie").GetString());

            // Both Host and Client perform simultaneous UDP hole punching on their probed sockets
            var hostPunchTask = UdpHolePunchClient.TryConnectAsync(
                hostUdp,
                connectReady.SessionId!,
                clientUdpEp!,
                connectReady.PunchCookie!,
                TimeSpan.FromSeconds(4));

            var clientPunchTask = UdpHolePunchClient.TryConnectAsync(
                clientUdp,
                connectReady.SessionId!,
                connectReady.HostUdpEndpoint!,
                connectReady.PunchCookie!,
                TimeSpan.FromSeconds(4));

            await Task.WhenAll(hostPunchTask, clientPunchTask);
            using var hostP2p = await hostPunchTask;
            using var clientP2p = await clientPunchTask;

            Assert.NotNull(hostP2p);
            Assert.NotNull(clientP2p);

            // Run full TLS 1.3 + ECDSA SHA-256 cert pinning + 128 KB RemoteFrame transfer over P2P UDP!
            using var hostSsl = new SslStream(hostP2p!.Stream, leaveInnerStreamOpen: true);
            X509Certificate2? seenCert = null;
            using var clientSsl = new SslStream(clientP2p!.Stream, leaveInnerStreamOpen: true, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var copy = new X509Certificate2(cert);
                if (!string.Equals(RemoteIdentityStore.ComputeFingerprintSha256(copy.RawData), hostStore.CertFingerprintSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                seenCert = X509CertificateLoader.LoadCertificate(copy.RawData);
                return true;
            });

            await Task.WhenAll(
                hostSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = hostStore.HostCertificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }),
                clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = $"glintbox-{hostStore.HostId}",
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }));

            Assert.NotNull(seenCert);
            seenCert!.Dispose();

            var fakeVideo = new byte[128 * 1024];
            new Random(5566).NextBytes(fakeVideo);
            var encodedFrame = RemoteFrameProtocol.EncodeVideoPayload(987654, isKeyframe: true, fakeVideo);
            await RemoteFrameProtocol.WriteFrameAsync(hostSsl, RemoteFrameType.VideoFrame, 1, encodedFrame, CancellationToken.None);

            var recvFrame = await RemoteFrameProtocol.ReadFrameAsync(clientSsl, CancellationToken.None);
            Assert.NotNull(recvFrame);
            Assert.Equal(RemoteFrameType.VideoFrame, recvFrame!.Value.Type);
            var (pts, isKey, annexB) = RemoteFrameProtocol.DecodeVideoPayload(recvFrame.Value.Payload);
            Assert.Equal(987654L, pts);
            Assert.True(isKey);
            Assert.Equal(SHA256.HashData(fakeVideo), SHA256.HashData(annexB.Span));

            // CRITICAL: 0 bytes passed through the VPS relay server!
            Assert.Equal(0, server.TotalBytesRelayed);
            Assert.Equal(0, server.ActiveTunnelCount);
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { }
            try { Directory.Delete(clientDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RelayServerEngine_BindRelayNowSignal_TriggersSeamlessRelayFallback()
    {
        var hostDir = Path.Combine(Path.GetTempPath(), $"gb_fb_host_{Guid.NewGuid():N}");
        try
        {
            using var hostStore = new RemoteIdentityStore(hostDir);
            await using var server = new RelayServerEngine(new RelayServerOptions
            {
                ListenIp = "127.0.0.1",
                TcpPort = 0,
                UdpPort = 0,
                EnableUdpReflector = true,
                AccessToken = RelayTestSecret,
                PendingTunnelTtl = TimeSpan.FromSeconds(15),
                HostHeartbeatTimeout = TimeSpan.FromSeconds(15),
                Quiet = true
            });
            server.Start();

            var serverAddr = $"127.0.0.1:{server.BoundTcpPort}";

            using var hostCtrl = await RelayWireClient.ConnectAndReadHelloAsync(serverAddr, TimeSpan.FromSeconds(5));
            await hostCtrl.WriteJsonAsync(new
            {
                type = "register_host",
                hostId = hostStore.HostId,
                hostName = "HostPC-Fallback",
                certFingerprintSha256 = hostStore.CertFingerprintSha256,
                publicKeySpkiBase64 = hostStore.GetHostPublicKeySpkiBase64(),
                listenPort = 19789,
                lanIps = Array.Empty<string>(),
                publicIpv6s = Array.Empty<string>(),
                udpEndpoint = "127.0.0.1:1", // unreachable port simulates blocked P2P NAT
                hostSignatureBase64 = Convert.ToBase64String(hostStore.SignWithHostKeyDer(
                    RelayWireClient.BuildHostRegistrationPayloadBytes(hostCtrl.Hello.Nonce, hostStore.HostId))),
                authMac = RelayWireClient.ComputeAuthMacBase64(RelayTestSecret, hostCtrl.Hello.Nonce, "register_host", hostStore.HostId)
            });
            using var regDoc = await hostCtrl.ReadJsonAsync();
            Assert.Equal("registered", regDoc!.RootElement.GetProperty("type").GetString());

            using var clientUdp = new UdpClient(AddressFamily.InterNetwork);
            var clientUdpEp = await RelayWireClient.ProbeUdpOnSocketAsync(clientUdp, serverAddr, server.BoundUdpPort);
            Assert.NotNull(clientUdpEp);

            var incomingTask = hostCtrl.ReadJsonAsync();
            var reqTask = RelayWireClient.RequestConnectAsync(
                serverAddr, RelayTestSecret, "cli_fb", "ClientFB", hostStore.HostId, clientUdpEp);
            await Task.WhenAll(incomingTask, reqTask);
            using var incomingDoc = await incomingTask;
            var connectReady = await reqTask;

            Assert.True(connectReady.P2pEnabled);
            Assert.Equal("incoming_connect", incomingDoc!.RootElement.GetProperty("type").GetString());

            // Client punch fails fast on blocked port -> falls back to Relay BindDataTunnelAsync
            var punchFailed = await UdpHolePunchClient.TryConnectAsync(
                clientUdp, connectReady.SessionId!, connectReady.HostUdpEndpoint!, connectReady.PunchCookie!, TimeSpan.FromMilliseconds(250));
            Assert.Null(punchFailed);

            var bindRelayNowTask = hostCtrl.ReadJsonAsync();
            var clientBindTask = RelayWireClient.BindDataTunnelAsync(
                serverAddr, RelayTestSecret, connectReady.SessionId!, "client", connectReady.BindToken!, TimeSpan.FromSeconds(5));

            // Host must receive bind_relay_now immediately on persistent control socket!
            using var nowDoc = await bindRelayNowTask;
            Assert.NotNull(nowDoc);
            Assert.Equal("bind_relay_now", nowDoc!.RootElement.GetProperty("type").GetString());
            Assert.Equal(connectReady.SessionId, nowDoc.RootElement.GetProperty("sessionId").GetString());
            var hostRelayToken = nowDoc.RootElement.GetProperty("bindToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(hostRelayToken));

            using var hostTunnel = await RelayWireClient.BindDataTunnelAsync(
                serverAddr, RelayTestSecret, connectReady.SessionId!, "host", hostRelayToken!, TimeSpan.FromSeconds(5));
            using var clientTunnel = await clientBindTask;

            using var hostSsl = new SslStream(hostTunnel.Stream, leaveInnerStreamOpen: true);
            using var clientSsl = new SslStream(clientTunnel.Stream, leaveInnerStreamOpen: true, (_, _, _, _) => true);
            await Task.WhenAll(
                hostSsl.AuthenticateAsServerAsync(hostStore.HostCertificate),
                clientSsl.AuthenticateAsClientAsync($"glintbox-{hostStore.HostId}"));

            var clip = RemoteFrameProtocol.EncodeJson(RemoteFrameType.ClipboardText, new ClipboardMessage { Text = "Fallback-OK", Sha256 = "1" });
            await RemoteFrameProtocol.WriteFrameAsync(clientSsl, RemoteFrameType.ClipboardText, 0, clip, CancellationToken.None);
            var recv = await RemoteFrameProtocol.ReadFrameAsync(hostSsl, CancellationToken.None);
            Assert.NotNull(recv);
            Assert.Equal("Fallback-OK", RemoteFrameProtocol.DecodeJson<ClipboardMessage>(recv!.Value.Payload)!.Text);
            Assert.True(server.TotalBytesRelayed > 0);
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UdpHolePunchClient_ExtraLanCandidateWins_WhenPrimaryEndpointIsUnreachable()
    {
        var hostDir = Path.Combine(Path.GetTempPath(), $"gb_lan_cand_host_{Guid.NewGuid():N}");
        try
        {
            using var hostStore = new RemoteIdentityStore(hostDir);
            await using var server = new RelayServerEngine(new RelayServerOptions
            {
                ListenIp = "127.0.0.1",
                TcpPort = 0,
                UdpPort = 0,
                EnableUdpReflector = true,
                AccessToken = RelayTestSecret,
                PendingTunnelTtl = TimeSpan.FromSeconds(15),
                HostHeartbeatTimeout = TimeSpan.FromSeconds(15),
                Quiet = true
            });
            server.Start();

            var serverAddr = $"127.0.0.1:{server.BoundTcpPort}";
            using var hostUdp = RelayWireClient.CreateDirectUdpClient(new IPEndPoint(IPAddress.Loopback, server.BoundUdpPort));
            hostUdp.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var hostLanUdpEp = $"127.0.0.1:{((IPEndPoint)hostUdp.Client.LocalEndPoint!).Port}";

            using var hostCtrl = await RelayWireClient.ConnectAndReadHelloAsync(serverAddr, TimeSpan.FromSeconds(5));
            await hostCtrl.WriteJsonAsync(new
            {
                type = "register_host",
                hostId = hostStore.HostId,
                hostName = "HostPC-LanCand",
                certFingerprintSha256 = hostStore.CertFingerprintSha256,
                publicKeySpkiBase64 = hostStore.GetHostPublicKeySpkiBase64(),
                listenPort = 19789,
                lanIps = new[] { "127.0.0.1" },
                publicIpv6s = Array.Empty<string>(),
                udpEndpoint = "127.0.0.1:1",
                lanUdpEndpoints = new[] { hostLanUdpEp },
                hostSignatureBase64 = Convert.ToBase64String(hostStore.SignWithHostKeyDer(
                    RelayWireClient.BuildHostRegistrationPayloadBytes(hostCtrl.Hello.Nonce, hostStore.HostId))),
                authMac = RelayWireClient.ComputeAuthMacBase64(RelayTestSecret, hostCtrl.Hello.Nonce, "register_host", hostStore.HostId)
            });
            using var regDoc = await hostCtrl.ReadJsonAsync();
            Assert.Equal("registered", regDoc!.RootElement.GetProperty("type").GetString());

            using var clientUdp = RelayWireClient.CreateDirectUdpClient(new IPEndPoint(IPAddress.Loopback, server.BoundUdpPort));
            clientUdp.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var clientLanUdpEp = $"127.0.0.1:{((IPEndPoint)clientUdp.Client.LocalEndPoint!).Port}";
            Assert.NotNull(RelayWireClient.GetLocalUdpEndpoints(clientUdp));

            var incomingTask = hostCtrl.ReadJsonAsync();
            var reqTask = RelayWireClient.RequestConnectAsync(
                serverAddr,
                RelayTestSecret,
                "cli_lan",
                "ClientLanCand",
                hostStore.HostId,
                clientUdpEndpoint: "127.0.0.1:2",
                clientLanUdpEndpoints: new[] { clientLanUdpEp });

            await Task.WhenAll(incomingTask, reqTask);
            using var incomingDoc = await incomingTask;
            var connectReady = await reqTask;

            Assert.True(connectReady.P2pEnabled);
            Assert.Contains(hostLanUdpEp, connectReady.HostLanUdpEndpoints);
            var incClientLan = incomingDoc!.RootElement.GetProperty("clientLanUdpEndpoints").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(clientLanUdpEp, incClientLan);

            var hostPunchTask = UdpHolePunchClient.TryConnectAsync(
                hostUdp, connectReady.SessionId!, "127.0.0.1:2", connectReady.PunchCookie!, TimeSpan.FromSeconds(3),
                extraPeerEndpoints: new[] { clientLanUdpEp });
            var clientPunchTask = UdpHolePunchClient.TryConnectAsync(
                clientUdp, connectReady.SessionId!, "127.0.0.1:1", connectReady.PunchCookie!, TimeSpan.FromSeconds(3),
                extraPeerEndpoints: connectReady.HostLanUdpEndpoints);

            await Task.WhenAll(hostPunchTask, clientPunchTask);
            using var hostP2p = await hostPunchTask;
            using var clientP2p = await clientPunchTask;

            Assert.NotNull(hostP2p);
            Assert.NotNull(clientP2p);

            var probeBytes = "LAN-CANDIDATE-WIN"u8.ToArray();
            await clientP2p!.Stream.WriteAsync(probeBytes);
            var buf = new byte[64];
            var read = await hostP2p!.Stream.ReadAsync(buf);
            Assert.Equal("LAN-CANDIDATE-WIN", System.Text.Encoding.UTF8.GetString(buf, 0, read));
            Assert.Equal(0, server.TotalBytesRelayed);
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GlintUdpTunnel_TailLossProbe_RecoversFinalPacketFast()
    {
        var connId = GlintUdpProtocol.ComputeConnId("tlp-tail-recovery");
        GlintUdpTunnel? tunnelA = null;
        GlintUdpTunnel? tunnelB = null;
        var dropTailOnce = 0;

        tunnelA = new GlintUdpTunnel(connId, (pkt, len) =>
        {
            var copy = pkt.AsSpan(0, len).ToArray();
            if (GlintUdpProtocol.TryParseHeader(copy, out var type, out _, out var seq, out _, out _, out _, out _) &&
                type == GlintUdpProtocol.TypeData &&
                seq == 3 &&
                Interlocked.CompareExchange(ref dropTailOnce, 0, 1) == 1)
            {
                return ValueTask.CompletedTask;
            }
            _ = Task.Run(async () =>
            {
                await Task.Delay(4).ConfigureAwait(false);
                tunnelB?.OnDatagramReceived(copy);
            });
            return ValueTask.CompletedTask;
        });

        tunnelB = new GlintUdpTunnel(connId, (pkt, len) =>
        {
            var copy = pkt.AsSpan(0, len).ToArray();
            _ = Task.Run(async () =>
            {
                await Task.Delay(4).ConfigureAwait(false);
                tunnelA?.OnDatagramReceived(copy);
            });
            return ValueTask.CompletedTask;
        });

        using var streamA = new GlintUdpStream(tunnelA);
        using var streamB = new GlintUdpStream(tunnelB);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 2 packets warm-up so peer immediately sends ACK (seq 2 triggers immediate ACK) and primes sRTT (~8-15ms)
        var warmup = new byte[GlintUdpProtocol.Mss + 100];
        new Random(111).NextBytes(warmup);
        await streamA.WriteAsync(warmup, testCts.Token);

        var warmBuf = new byte[warmup.Length];
        var warmOff = 0;
        while (warmOff < warmBuf.Length)
        {
            var n = await streamB.ReadAsync(warmBuf.AsMemory(warmOff, warmBuf.Length - warmOff), testCts.Token);
            Assert.True(n > 0);
            warmOff += n;
        }
        await Task.Delay(35, testCts.Token);

        // Now drop the single tail packet (seq 3) once; TLP must recover well under 200ms (without waiting 300ms+ RTO)
        Volatile.Write(ref dropTailOnce, 1);
        var tail = new byte[120];
        new Random(222).NextBytes(tail);

        var sw = Stopwatch.StartNew();
        await streamA.WriteAsync(tail, testCts.Token);
        var tailBuf = new byte[tail.Length];
        var tailOff = 0;
        while (tailOff < tailBuf.Length)
        {
            var n = await streamB.ReadAsync(tailBuf.AsMemory(tailOff, tailBuf.Length - tailOff), testCts.Token);
            Assert.True(n > 0);
            tailOff += n;
        }
        sw.Stop();

        Assert.Equal(tail, tailBuf);
        Assert.True(tunnelA.Retransmits >= 1, $"Expected TLP retransmit, actual Retransmits={tunnelA.Retransmits}");
        Assert.True(sw.ElapsedMilliseconds < 200, $"Tail loss recovery took {sw.ElapsedMilliseconds}ms, expected < 200ms via TLP");
    }

    [Fact]
    public async Task GlintUdpTunnel_SingleHoleWithSack_KeepsInFlightSpanBounded()
    {
        var connId = GlintUdpProtocol.ComputeConnId("span-bound-sack-hole");
        GlintUdpTunnel? tunnelA = null;
        GlintUdpTunnel? tunnelB = null;
        byte[]? heldSeq1 = null;
        var seq1Released = 0;

        tunnelA = new GlintUdpTunnel(connId, (pkt, len) =>
        {
            var copy = pkt.AsSpan(0, len).ToArray();
            if (GlintUdpProtocol.TryParseHeader(copy, out var type, out _, out var seq, out _, out _, out _, out _) &&
                type == GlintUdpProtocol.TypeData &&
                seq == 1 &&
                Volatile.Read(ref seq1Released) == 0)
            {
                Interlocked.CompareExchange(ref heldSeq1, copy, null);
                return ValueTask.CompletedTask;
            }
            _ = Task.Run(() => tunnelB?.OnDatagramReceived(copy));
            return ValueTask.CompletedTask;
        });

        tunnelB = new GlintUdpTunnel(connId, (pkt, len) =>
        {
            var copy = pkt.AsSpan(0, len).ToArray();
            _ = Task.Run(() => tunnelA?.OnDatagramReceived(copy));
            return ValueTask.CompletedTask;
        });

        using var streamA = new GlintUdpStream(tunnelA);
        using var streamB = new GlintUdpStream(tunnelB);
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 180 KB (> 150 packets) cannot complete while seq 1 is held if in-flight sequence span is properly enforced
        var payload = new byte[180 * 1024];
        new Random(333).NextBytes(payload);
        var recvBuf = new byte[payload.Length];

        var writeTask = streamA.WriteAsync(payload, testCts.Token).AsTask();
        var readTask = Task.Run(async () =>
        {
            var off = 0;
            while (off < recvBuf.Length)
            {
                var n = await streamB.ReadAsync(recvBuf.AsMemory(off, recvBuf.Length - off), testCts.Token).ConfigureAwait(false);
                if (n <= 0) throw new EndOfStreamException();
                off += n;
            }
        });

        await Task.Delay(80, testCts.Token);

        Assert.False(writeTask.IsCompleted, "Sender must pause when seq 1 is unacked instead of overflowing receiver OOO window");
        Assert.InRange(tunnelA.InFlightPackets, 1, 128);

        Volatile.Write(ref seq1Released, 1);
        var captured = Interlocked.Exchange(ref heldSeq1, null);
        Assert.NotNull(captured);
        tunnelB.OnDatagramReceived(captured!);

        await Task.WhenAll(writeTask, readTask);
        Assert.Equal(SHA256.HashData(payload), SHA256.HashData(recvBuf));
    }
}
