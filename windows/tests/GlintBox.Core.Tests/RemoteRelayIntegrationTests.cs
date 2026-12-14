using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using GlintBox.RelayServer;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Protocol;
using GlintBox.Remote.Core.Relay;
using GlintBox.Remote.Core.Security;

namespace GlintBox.Core.Tests;

public class RemoteRelayIntegrationTests
{
    private const string RelayTestSecret = "glintbox_test_relay_secret_987654";

    [Fact]
    public void RelayEndpointHelper_ParsesIpv4Ipv6TlsAndRejectsInvalid()
    {
        Assert.True(RelayEndpointHelper.TryParseHostPort("1.2.3.4:19790", out var h1, out var p1, out var tls1));
        Assert.Equal("1.2.3.4", h1);
        Assert.Equal(19790, p1);
        Assert.False(tls1);

        Assert.True(RelayEndpointHelper.TryParseHostPort("relay.example.com", out var h2, out var p2, out var tls2));
        Assert.Equal("relay.example.com", h2);
        Assert.Equal(19790, p2);
        Assert.False(tls2);

        Assert.True(RelayEndpointHelper.TryParseHostPort("[240e:1234::1]:19800", out var h3, out var p3, out var tls3));
        Assert.Equal("240e:1234::1", h3);
        Assert.Equal(19800, p3);
        Assert.False(tls3);

        Assert.True(RelayEndpointHelper.TryParseHostPort("240e:1234::1", out var h4, out var p4, out var tls4));
        Assert.Equal("240e:1234::1", h4);
        Assert.Equal(19790, p4);
        Assert.False(tls4);

        Assert.True(RelayEndpointHelper.TryParseHostPort("tls://relay.example.com", out var h5, out var p5, out var tls5));
        Assert.Equal("relay.example.com", h5);
        Assert.Equal(443, p5);
        Assert.True(tls5);

        Assert.False(RelayEndpointHelper.TryParseHostPort("", out _, out _, out _));
        Assert.False(RelayEndpointHelper.TryParseHostPort("host:99999", out _, out _, out _));
    }

    [Fact]
    public void PairingOffer_SupportsOptionalRelayAndPreservesV1Compatibility()
    {
        var fp = new string('A', 64);
        var v1Uri = $"glintbox-rd://pair?v=1&hostId=h1&hostName=DevPC&fp={fp}&token=tok1&port=19789&ips=192.168.1.10";
        var v1 = RemotePairingOffer.TryParsePairingUri(v1Uri, out var v1Err);
        Assert.Null(v1Err);
        Assert.NotNull(v1);
        Assert.Null(v1!.RelayServer);
        Assert.Null(v1.RelayToken);

        var dir = Path.Combine(Path.GetTempPath(), $"gb_rd_rel_pair_{Guid.NewGuid():N}");
        try
        {
            using var store = new RemoteIdentityStore(dir);
            var offer = store.CreatePairingOffer(
                19789,
                new[] { "192.168.1.10" },
                TimeSpan.FromMinutes(2),
                relayServer: "203.0.113.10:19790",
                relayToken: "my_relay_tok");
            var uri = offer.ToPairingUri();
            var parsed = RemotePairingOffer.TryParsePairingUri(uri, out var err);
            Assert.Null(err);
            Assert.NotNull(parsed);
            Assert.Equal("203.0.113.10:19790", parsed!.RelayServer);
            Assert.Equal("my_relay_tok", parsed.RelayToken);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RelayAuth_HmacVectorMatchesCrossPlatformSpec()
    {
        var mac = RelayWireClient.ComputeAuthMacBase64("secret-key-01", "nonce_abc", "query_hosts", "client_99");
        Assert.Equal("EGusndQHEeo2WJzE45jvPea2wgDlnODlrsz+TFszYOE=", mac);
        Assert.True(RelayAuth.VerifyAuthMac("secret-key-01", "nonce_abc", "query_hosts", "client_99", mac));
        Assert.False(RelayAuth.VerifyAuthMac("wrong-key", "nonce_abc", "query_hosts", "client_99", mac));
    }

    [Fact]
    public async Task RelayServerEngine_AuthUdpReflectorAndZeroTrustTlsSplice_WorkEndToEnd()
    {
        var hostDir = Path.Combine(Path.GetTempPath(), $"gb_rel_host_{Guid.NewGuid():N}");
        var clientDir = Path.Combine(Path.GetTempPath(), $"gb_rel_cli_{Guid.NewGuid():N}");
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
                Quiet = true
            });
            server.Start();

            Assert.True(server.BoundTcpPort > 0);
            Assert.True(server.BoundUdpPort > 0);
            var serverAddr = $"127.0.0.1:{server.BoundTcpPort}";

            // 1. UDP Reflector probe
            var udpMapped = await RelayWireClient.ProbeUdpEndpointAsync(serverAddr, server.BoundUdpPort);
            Assert.NotNull(udpMapped);
            Assert.StartsWith("127.0.0.1:", udpMapped!);

            // 2. Wrong shared secret rejected on query_hosts
            var badAuthRes = await RelayWireClient.QueryHostsAsync(serverAddr, "wrong-secret", clientStore.HostId, new[] { hostStore.HostId });
            Assert.False(badAuthRes.Ok);

            // 3. Forged ECDSA host signature rejected on register_host
            using (var badRegConn = await RelayWireClient.ConnectAndReadHelloAsync(serverAddr, TimeSpan.FromSeconds(5)))
            {
                using var attackerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var forgedSig = attackerKey.SignData(
                    RelayWireClient.BuildHostRegistrationPayloadBytes(badRegConn.Hello.Nonce, hostStore.HostId),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence);
                await badRegConn.WriteJsonAsync(new
                {
                    type = "register_host",
                    hostId = hostStore.HostId,
                    hostName = hostStore.HostName,
                    certFingerprintSha256 = hostStore.CertFingerprintSha256,
                    publicKeySpkiBase64 = hostStore.GetHostPublicKeySpkiBase64(),
                    listenPort = 19789,
                    lanIps = new[] { "192.168.1.55" },
                    publicIpv6s = new[] { "2001:db8::55" },
                    hostSignatureBase64 = Convert.ToBase64String(forgedSig),
                    authMac = RelayWireClient.ComputeAuthMacBase64(RelayTestSecret, badRegConn.Hello.Nonce, "register_host", hostStore.HostId)
                });
                using var regFailDoc = await badRegConn.ReadJsonAsync();
                Assert.NotNull(regFailDoc);
                Assert.False(regFailDoc!.RootElement.GetProperty("ok").GetBoolean());
            }

            // 4. Legitimate Host registration & heartbeat
            using var hostCtrl = await RelayWireClient.ConnectAndReadHelloAsync(serverAddr, TimeSpan.FromSeconds(5));
            var validHostSig = hostStore.SignWithHostKeyDer(RelayWireClient.BuildHostRegistrationPayloadBytes(hostCtrl.Hello.Nonce, hostStore.HostId));
            await hostCtrl.WriteJsonAsync(new
            {
                type = "register_host",
                hostId = hostStore.HostId,
                hostName = "HostPC-Stage2",
                certFingerprintSha256 = hostStore.CertFingerprintSha256,
                publicKeySpkiBase64 = hostStore.GetHostPublicKeySpkiBase64(),
                listenPort = 19789,
                lanIps = new[] { "192.168.1.55" },
                publicIpv6s = new[] { "2001:db8::55" },
                udpEndpoint = udpMapped,
                hostSignatureBase64 = Convert.ToBase64String(validHostSig),
                authMac = RelayWireClient.ComputeAuthMacBase64(RelayTestSecret, hostCtrl.Hello.Nonce, "register_host", hostStore.HostId)
            });
            using var regOkDoc = await hostCtrl.ReadJsonAsync();
            Assert.NotNull(regOkDoc);
            Assert.True(regOkDoc!.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, server.OnlineHostCount);

            // Heartbeat ack check
            await hostCtrl.WriteJsonAsync(new { type = "heartbeat", lanIps = new[] { "192.168.1.55" } });
            using var hbAckDoc = await hostCtrl.ReadJsonAsync();
            Assert.NotNull(hbAckDoc);
            Assert.Equal("heartbeat_ack", hbAckDoc!.RootElement.GetProperty("type").GetString());

            // HostId hijack prevention while Host is online
            using (var hijackConn = await RelayWireClient.ConnectAndReadHelloAsync(serverAddr, TimeSpan.FromSeconds(5)))
            {
                using var attackerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var hijackSig = attackerKey.SignData(
                    RelayWireClient.BuildHostRegistrationPayloadBytes(hijackConn.Hello.Nonce, hostStore.HostId),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence);
                await hijackConn.WriteJsonAsync(new
                {
                    type = "register_host",
                    hostId = hostStore.HostId,
                    hostName = "EvilHost",
                    certFingerprintSha256 = new string('F', 64),
                    publicKeySpkiBase64 = Convert.ToBase64String(attackerKey.ExportSubjectPublicKeyInfo()),
                    listenPort = 19789,
                    hostSignatureBase64 = Convert.ToBase64String(hijackSig),
                    authMac = RelayWireClient.ComputeAuthMacBase64(RelayTestSecret, hijackConn.Hello.Nonce, "register_host", hostStore.HostId)
                });
                using var hijackResp = await hijackConn.ReadJsonAsync();
                Assert.NotNull(hijackResp);
                Assert.False(hijackResp!.RootElement.GetProperty("ok").GetBoolean());
            }

            // 5. Client queries host online status
            var queryRes = await RelayWireClient.QueryHostsAsync(serverAddr, RelayTestSecret, clientStore.HostId, new[] { hostStore.HostId });
            Assert.True(queryRes.Ok);
            Assert.Single(queryRes.Hosts);
            Assert.True(queryRes.Hosts[0].Online);
            Assert.Equal("HostPC-Stage2", queryRes.Hosts[0].HostName);
            Assert.Contains("2001:db8::55", queryRes.Hosts[0].PublicIpv6s);
            Assert.Equal(udpMapped, queryRes.Hosts[0].UdpEndpoint);

            // 6. Client requests tunnel -> Relay notifies Host -> Reject forged bindToken -> Pair valid Host+Client tunnels
            var connectRes = await RelayWireClient.RequestConnectAsync(serverAddr, RelayTestSecret, clientStore.HostId, "ClientPC", hostStore.HostId);
            Assert.True(connectRes.Ok);
            Assert.False(string.IsNullOrWhiteSpace(connectRes.SessionId));
            Assert.False(string.IsNullOrWhiteSpace(connectRes.BindToken));

            using var incomingDoc = await hostCtrl.ReadJsonAsync();
            Assert.NotNull(incomingDoc);
            Assert.Equal("incoming_connect", incomingDoc!.RootElement.GetProperty("type").GetString());
            var sessionId = incomingDoc.RootElement.GetProperty("sessionId").GetString()!;
            var hostBindToken = incomingDoc.RootElement.GetProperty("bindToken").GetString()!;
            Assert.Equal(connectRes.SessionId, sessionId);

            // Wrong bindToken rejected cleanly
            await Assert.ThrowsAnyAsync<Exception>(() => RelayWireClient.BindDataTunnelAsync(
                serverAddr,
                RelayTestSecret,
                sessionId,
                "client",
                "forged-bind-token",
                TimeSpan.FromSeconds(3)));

            var bindHostTask = RelayWireClient.BindDataTunnelAsync(serverAddr, RelayTestSecret, sessionId, "host", hostBindToken, TimeSpan.FromSeconds(5));
            var bindClientTask = RelayWireClient.BindDataTunnelAsync(serverAddr, RelayTestSecret, sessionId, "client", connectRes.BindToken!, TimeSpan.FromSeconds(5));
            await Task.WhenAll(bindHostTask, bindClientTask);

            using var hostTunnel = await bindHostTask;
            using var clientTunnel = await bindClientTask;

            // 7. Full E2E TLS 1.2/1.3 + ECDSA Fingerprint Pinning + RemoteFrameProtocol exchange inside spliced relay tunnel!
            using var hostSsl = new SslStream(hostTunnel.Stream, leaveInnerStreamOpen: true);
            X509Certificate2? seenHostCert = null;
            using var clientSsl = new SslStream(clientTunnel.Stream, leaveInnerStreamOpen: true, (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var copy = new X509Certificate2(cert);
                if (!string.Equals(RemoteIdentityStore.ComputeFingerprintSha256(copy.RawData), hostStore.CertFingerprintSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                seenHostCert = X509CertificateLoader.LoadCertificate(copy.RawData);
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

            Assert.NotNull(seenHostCert);
            Assert.Equal(1, server.ActiveTunnelCount);

            // Exchange RemoteFrameProtocol AuthChallenge & Clipboard frame transparently over E2E encrypted relay
            var nonce = RandomNumberGenerator.GetBytes(32);
            var challenge = new AuthChallengeMessage
            {
                HostId = hostStore.HostId,
                HostName = "HostPC-Stage2",
                NonceBase64 = Convert.ToBase64String(nonce),
                HostSignatureBase64 = Convert.ToBase64String(hostStore.SignWithHostKeyDer(nonce))
            };
            await RemoteFrameProtocol.WriteFrameAsync(
                hostSsl,
                RemoteFrameType.AuthChallenge,
                0,
                RemoteFrameProtocol.EncodeJson(RemoteFrameType.AuthChallenge, challenge),
                CancellationToken.None);

            var recvChallengeFrame = await RemoteFrameProtocol.ReadFrameAsync(clientSsl, CancellationToken.None);
            Assert.NotNull(recvChallengeFrame);
            Assert.Equal(RemoteFrameType.AuthChallenge, recvChallengeFrame!.Value.Type);
            var decodedChallenge = RemoteFrameProtocol.DecodeJson<AuthChallengeMessage>(recvChallengeFrame.Value.Payload)!;
            Assert.True(RemoteIdentityStore.VerifyCertPublicKeyDer(
                seenHostCert!,
                Convert.FromBase64String(decodedChallenge.NonceBase64),
                Convert.FromBase64String(decodedChallenge.HostSignatureBase64)));
            seenHostCert!.Dispose();

            await RemoteFrameProtocol.WriteFrameAsync(
                clientSsl,
                RemoteFrameType.ClipboardText,
                0,
                RemoteFrameProtocol.EncodeJson(RemoteFrameType.ClipboardText, new ClipboardMessage { Text = "E2E-Secret-Clipboard-测试", Sha256 = "ok" }),
                CancellationToken.None);

            var recvClipFrame = await RemoteFrameProtocol.ReadFrameAsync(hostSsl, CancellationToken.None);
            Assert.NotNull(recvClipFrame);
            var decodedClip = RemoteFrameProtocol.DecodeJson<ClipboardMessage>(recvClipFrame!.Value.Payload)!;
            Assert.Equal("E2E-Secret-Clipboard-测试", decodedClip.Text);
            Assert.True(server.TotalBytesRelayed > 0);

            // Dispose endpoints and verify relay cleans up tunnel counter cleanly
            hostSsl.Dispose();
            clientSsl.Dispose();
            hostTunnel.Dispose();
            clientTunnel.Dispose();

            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (server.ActiveTunnelCount > 0 && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
            Assert.Equal(0, server.ActiveTunnelCount);
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { }
            try { Directory.Delete(clientDir, recursive: true); } catch { }
        }
    }
}
