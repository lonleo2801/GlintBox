using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using GlintBox.Remote.Client.Media;
using GlintBox.Remote.Core.Discovery;
using GlintBox.Remote.Core.Ipc;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Protocol;
using GlintBox.Remote.Core.Security;

namespace GlintBox.Core.Tests;

public class RemoteDesktopCoreTests
{
    [Fact]
    public void IdentityStore_GeneratesDpapiIdentity_And_PersistsTrustedDevices()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"gb_rd_id_{Guid.NewGuid():N}");
        try
        {
            string hostId;
            string fp;
            using (var store1 = new RemoteIdentityStore(tempDir))
            {
                hostId = store1.HostId;
                fp = store1.CertFingerprintSha256;
                Assert.False(string.IsNullOrWhiteSpace(hostId));
                Assert.Equal(64, fp.Length);

                using var clientKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var spkiB64 = Convert.ToBase64String(clientKey.ExportSubjectPublicKeyInfo());
                var dev = store1.AddOrUpdateTrustedDevice("dev_honor_01", "Honor Magic7", spkiB64, allowControl: true);
                Assert.Equal("dev_honor_01", dev.DeviceId);
                Assert.Equal(64, dev.PublicKeyFingerprintSha256.Length);

                var challenge = Encoding.UTF8.GetBytes("nonce_challenge_12345");
                var sig = RemoteIdentityStore.SignDer(clientKey, challenge);
                Assert.True(RemoteIdentityStore.VerifyDer(spkiB64, challenge, sig));
                Assert.False(RemoteIdentityStore.VerifyDer(spkiB64, Encoding.UTF8.GetBytes("tampered"), sig));
            }

            using (var store2 = new RemoteIdentityStore(tempDir))
            {
                Assert.Equal(hostId, store2.HostId);
                Assert.Equal(fp, store2.CertFingerprintSha256);

                var loaded = store2.FindTrustedDevice("dev_honor_01");
                Assert.NotNull(loaded);
                Assert.Equal("Honor Magic7", loaded!.DeviceName);
                Assert.True(store2.RevokeTrustedDevice("dev_honor_01"));
                Assert.Null(store2.FindTrustedDevice("dev_honor_01"));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PairingOffer_UriRoundTrip_And_OneTimeExpiryEnforcement()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"gb_rd_pair_{Guid.NewGuid():N}");
        try
        {
            using var store = new RemoteIdentityStore(tempDir);
            var t0 = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
            var offer = store.CreatePairingOffer(19789, new[] { "192.168.1.50", "10.0.0.8" }, TimeSpan.FromMinutes(2), t0);

            var uri = offer.ToPairingUri();
            var parsed = RemotePairingOffer.TryParsePairingUri(uri, out var error);
            Assert.Null(error);
            Assert.NotNull(parsed);
            Assert.Equal(store.HostId, parsed!.HostId);
            Assert.Equal(store.CertFingerprintSha256, parsed.CertFingerprintSha256);
            Assert.Equal(offer.Token, parsed.Token);
            Assert.Equal(19789, parsed.Port);
            Assert.Equal(new[] { "192.168.1.50", "10.0.0.8" }, parsed.LanIps);
            Assert.Equal(offer.ShortCode, RemoteIdentityStore.ComputeShortVerificationCode(parsed.CertFingerprintSha256, parsed.Token));

            // Token expires after 2 minutes
            Assert.False(store.TryConsumePairingToken(offer.Token, t0.AddMinutes(3)));

            // Fresh offer succeeds once and rejects replay
            var offer2 = store.CreatePairingOffer(19789, new[] { "192.168.1.50" }, TimeSpan.FromMinutes(2), t0);
            Assert.True(store.TryConsumePairingToken(offer2.Token, t0.AddSeconds(30)));
            Assert.False(store.TryConsumePairingToken(offer2.Token, t0.AddSeconds(31)));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FrameProtocol_RoundTrip_And_PrioritizedWriterDropsStaleDeltaFrames()
    {
        var videoPayload = RemoteFrameProtocol.EncodeVideoPayload(12345678L, isKeyframe: true, new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42 });
        using var ms = new MemoryStream();
        await RemoteFrameProtocol.WriteFrameAsync(ms, RemoteFrameType.VideoFrame, RemoteFrameProtocol.VideoFlagKeyframe, videoPayload, CancellationToken.None);
        ms.Position = 0;

        var decodedFrame = await RemoteFrameProtocol.ReadFrameAsync(ms, CancellationToken.None);
        Assert.NotNull(decodedFrame);
        Assert.Equal(RemoteFrameType.VideoFrame, decodedFrame!.Value.Type);
        var (pts, isKey, nal) = RemoteFrameProtocol.DecodeVideoPayload(decodedFrame.Value.Payload);
        Assert.Equal(12345678L, pts);
        Assert.True(isKey);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42 }, nal.ToArray());

        // Test prioritized writer: drops queued P-frames on backlog while keeping keyframes & control/input frames first
        using var writer = new PrioritizedFrameWriter();
        writer.Enqueue(RemoteFrameType.VideoFrame, 0, RemoteFrameProtocol.EncodeVideoPayload(1, false, new byte[] { 1 }));
        writer.Enqueue(RemoteFrameType.VideoFrame, RemoteFrameProtocol.VideoFlagKeyframe, RemoteFrameProtocol.EncodeVideoPayload(2, true, new byte[] { 2 }));
        writer.Enqueue(RemoteFrameType.VideoFrame, 0, RemoteFrameProtocol.EncodeVideoPayload(3, false, new byte[] { 3 }));
        // 4th video frame triggers drop of prior non-keyframes (pts 1 and pts 3), keeping keyframe pts 2!
        writer.Enqueue(RemoteFrameType.VideoFrame, 0, RemoteFrameProtocol.EncodeVideoPayload(4, false, new byte[] { 4 }));
        writer.Enqueue(RemoteFrameType.InputText, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.InputText, new InputTextMessage { Seq = 7, Text = "中文" }));

        Assert.True(writer.DroppedNonKeyframeCount >= 2);
        Assert.True(writer.TryDequeueNext(out var first));
        Assert.Equal(RemoteFrameType.InputText, first.Type); // Control/input dequeued BEFORE video

        Assert.True(writer.TryDequeueNext(out var v1));
        var (_, key1, _) = RemoteFrameProtocol.DecodeVideoPayload(v1.Payload);
        Assert.True(key1); // Keyframe survived

        Assert.True(writer.TryDequeueNext(out var v2));
        var (pts2, _, _) = RemoteFrameProtocol.DecodeVideoPayload(v2.Payload);
        Assert.Equal(4L, pts2); // Latest P-frame survived
        Assert.False(writer.TryDequeueNext(out _));
        Assert.Equal(0L, writer.QueuedVideoBytes);
    }

    [Fact]
    public async Task PrioritizedWriter_TracksQueuedVideoBytes_And_RaisesVideoQueueDrained()
    {
        using var writer = new PrioritizedFrameWriter();
        var drainedCount = 0;
        writer.VideoQueueDrained += () => Interlocked.Increment(ref drainedCount);

        var p1 = RemoteFrameProtocol.EncodeVideoPayload(10, true, new byte[120]);
        writer.Enqueue(RemoteFrameType.VideoFrame, RemoteFrameProtocol.VideoFlagKeyframe, p1);
        Assert.Equal(p1.Length, writer.QueuedVideoBytes);

        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource();
        var writeTask = writer.WriteLoopAsync(ms, cts.Token);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref drainedCount) == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        cts.Cancel();
        try { await writeTask; } catch (OperationCanceledException) { }

        Assert.True(Volatile.Read(ref drainedCount) >= 1);
        Assert.Equal(0L, writer.QueuedVideoBytes);
    }

    [Fact]
    public void IpcSerialization_And_MdnsPacketBuilder_Work()
    {
        var ev = new RemoteHostIpcEvent
        {
            Event = "state_changed",
            HostId = "abc123",
            Status = new ActiveSessionStatus { IsHostRunning = true, HasActiveClient = true, ClientDeviceName = "Pixel" }
        };
        var line = RemoteHostIpcEvent.SerializeEvent(ev);
        var back = RemoteHostIpcEvent.DeserializeEvent(line);
        Assert.NotNull(back);
        Assert.Equal("state_changed", back!.Event);
        Assert.Equal("Pixel", back.Status!.ClientDeviceName);

        using var responder = new LanDiscoveryResponder("host1", "DevPC", new string('A', 64), 19789);
        var pkt = responder.BuildMdnsResponse();
        if (LanDiscoveryResponder.GetLanIpv4Addresses().Count > 0)
        {
            Assert.NotNull(pkt);
            var text = Encoding.ASCII.GetString(pkt!);
            Assert.Contains("_glintbox-rd", text);
        }
    }

    [Fact]
    public void IdentityStore_VerifiesMutualPeerCertificate_And_PersistsPairedHosts()
    {
        var dirA = Path.Combine(Path.GetTempPath(), $"gb_rd_pa_{Guid.NewGuid():N}");
        var dirB = Path.Combine(Path.GetTempPath(), $"gb_rd_pb_{Guid.NewGuid():N}");
        try
        {
            string peerIdB, peerFpB, peerCertB, peerSpkiB;
            using (var storeB = new RemoteIdentityStore(dirB))
            {
                peerIdB = storeB.HostId;
                peerFpB = storeB.CertFingerprintSha256;
                peerCertB = storeB.GetHostCertificateDerBase64();
                peerSpkiB = storeB.GetHostPublicKeySpkiBase64();
            }

            Assert.True(RemoteIdentityStore.TryParseAndVerifyPeerCertificate(peerCertB, peerSpkiB, out var parsedFp));
            Assert.Equal(peerFpB, parsedFp);

            using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var wrongSpki = Convert.ToBase64String(wrongKey.ExportSubjectPublicKeyInfo());
            Assert.False(RemoteIdentityStore.TryParseAndVerifyPeerCertificate(peerCertB, wrongSpki, out _));

            using (var storeA1 = new RemoteIdentityStore(dirA))
            {
                storeA1.UpsertPairedHost(new PairedRemoteHost
                {
                    HostId = peerIdB,
                    HostName = "Office-PC",
                    CertFingerprintSha256 = parsedFp,
                    Port = 19789,
                    LanIps = new List<string> { "192.168.10.22" }
                });
                storeA1.UpdatePairedHostEndpoint(peerIdB, "192.168.10.99", 19800);
            }

            using (var storeA2 = new RemoteIdentityStore(dirA))
            {
                var hosts = storeA2.GetPairedHosts();
                Assert.Single(hosts);
                Assert.Equal("Office-PC", hosts[0].HostName);
                Assert.Equal(19800, hosts[0].Port);
                Assert.Equal("192.168.10.99", hosts[0].LanIps[0]);
                Assert.True(storeA2.RemovePairedHost(peerIdB));
                Assert.Empty(storeA2.GetPairedHosts());
            }
        }
        finally
        {
            try { Directory.Delete(dirA, recursive: true); } catch { }
            try { Directory.Delete(dirB, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ClientMediaDecoders_Configure_And_Dispose_WithoutCrashing()
    {
        try
        {
            using var h264Dec = new MfH264Decoder();
            h264Dec.Configure(1280, 720);
            // Non-keyframe dropped safely while awaiting IDR
            var dropped = h264Dec.DecodeAnnexB(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A }, 33_333L, isKeyframe: false);
            Assert.Empty(dropped);

            using var aacDec = new MfAacDecoderPlayer();
            aacDec.Configure(48000, 2, new byte[] { 0x11, 0x90 }, enablePlayback: false);
        }
        catch (Exception ex) when (IsMissingMediaFoundationOnCi(ex))
        {
            return;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static bool IsMissingMediaFoundationOnCi(Exception ex)
    {
        var isCi = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CI")) ||
                   !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        if (!isCi) return false;
        if (ex is DllNotFoundException or EntryPointNotFoundException) return true;
        if (ex is COMException cex)
        {
            return unchecked((uint)cex.HResult) is 0x80040154u or 0x8007007Eu or 0xC00D36B4u;
        }
        return false;
    }

    [Fact]
    public void IdentityStore_MultipleInstancesSameDir_DoNotClobberDevicesOrPairedHosts()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"gb_rd_conc_{Guid.NewGuid():N}");
        try
        {
            using var store1 = new RemoteIdentityStore(dir);
            using var store2 = new RemoteIdentityStore(dir);

            using var key1 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var key2 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki1 = Convert.ToBase64String(key1.ExportSubjectPublicKeyInfo());
            var spki2 = Convert.ToBase64String(key2.ExportSubjectPublicKeyInfo());

            store1.AddOrUpdateTrustedDevice("dev-1", "Phone-1", spki1);
            store2.AddOrUpdateTrustedDevice("dev-2", "PC-2", spki2);

            store1.UpsertPairedHost(new PairedRemoteHost
            {
                HostId = "host-1",
                HostName = "Host-One",
                CertFingerprintSha256 = new string('A', 64),
                Port = 19789,
                LanIps = new List<string> { "192.168.1.10" }
            });
            store2.UpsertPairedHost(new PairedRemoteHost
            {
                HostId = "host-2",
                HostName = "Host-Two",
                CertFingerprintSha256 = new string('B', 64),
                Port = 19790,
                LanIps = new List<string> { "192.168.1.20" }
            });

            var devs1 = store1.GetTrustedDevices();
            var devs2 = store2.GetTrustedDevices();
            Assert.Equal(2, devs1.Count);
            Assert.Equal(2, devs2.Count);
            Assert.Contains(devs1, d => d.DeviceId == "dev-1");
            Assert.Contains(devs1, d => d.DeviceId == "dev-2");

            var hosts1 = store1.GetPairedHosts();
            var hosts2 = store2.GetPairedHosts();
            Assert.Equal(2, hosts1.Count);
            Assert.Equal(2, hosts2.Count);
            Assert.Contains(hosts1, h => h.HostId == "host-1");
            Assert.Contains(hosts1, h => h.HostId == "host-2");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
