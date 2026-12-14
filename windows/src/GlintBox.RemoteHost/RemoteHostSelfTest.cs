using System.IO;
using System.Security.Cryptography;
using System.Text;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Security;
using GlintBox.RemoteHost.Media;

namespace GlintBox.RemoteHost;

public static class RemoteHostSelfTest
{
    public static int Run()
    {
        Console.WriteLine("[RemoteHost --self-test] 1/3 Checking ECDSA P-256 identity & pairing...");
        var tmpDir = Path.Combine(Path.GetTempPath(), $"gb_rh_self_{Guid.NewGuid():N}");
        try
        {
            using var store = new RemoteIdentityStore(tmpDir);
            var offer = store.CreatePairingOffer(19789, new[] { "127.0.0.1" }, TimeSpan.FromMinutes(2));
            var parsed = RemotePairingOffer.TryParsePairingUri(offer.ToPairingUri(), out var err);
            if (parsed is null || err is not null)
            {
                Console.Error.WriteLine($"Pairing URI parse failed: {err}");
                return 2;
            }
            var nonce = RandomNumberGenerator.GetBytes(32);
            var sig = store.SignWithHostKeyDer(nonce);
            if (!RemoteIdentityStore.VerifyCertPublicKeyDer(store.HostCertificate, nonce, sig))
            {
                Console.Error.WriteLine("Host ECDSA P-256 signature verification failed");
                return 3;
            }

            Console.WriteLine("[RemoteHost --self-test] 2/3 Checking Media Foundation H.264 MFT encoding...");
            using var h264 = new MfH264Encoder();
            var (w, h) = h264.Configure(1280, 720, maxWidth: 1280, fps: 30, bitrateKbps: 3500);
            var bgra = new byte[w * h * 4];
            var totalH264Bytes = 0;
            var gotKeyframe = false;
            var sawSps = false;
            var sawPps = false;
            var sawIdr = false;

            for (var f = 0; f < 120; f++)
            {
                if (f == 60)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }

                for (var y = 0; y < h; y += 8)
                {
                    for (var x = 0; x < w; x += 8)
                    {
                        var off = (y * w + x) * 4;
                        bgra[off] = (byte)((x + f * 17) & 0xFF);
                        bgra[off + 1] = (byte)((y + f * 9) & 0xFF);
                        bgra[off + 2] = (byte)((f * 41) & 0xFF);
                        bgra[off + 3] = 255;
                    }
                }

                var outs = h264.EncodeBgraFrame(bgra, w, h, f * 33_333L, forceKeyframe: f == 0);
                foreach (var enc in outs)
                {
                    totalH264Bytes += enc.AnnexBData.Length;
                    if (enc.IsKeyframe) gotKeyframe = true;
                    foreach (var nal in MfH264Encoder.SplitAnnexBNalus(enc.AnnexBData))
                    {
                        if (nal.Length == 0) continue;
                        var nt = nal[0] & 0x1F;
                        if (nt == 7) sawSps = true;
                        else if (nt == 8) sawPps = true;
                        else if (nt == 5) sawIdr = true;
                    }
                }
            }

            if (totalH264Bytes == 0 || !gotKeyframe || !sawSps || !sawPps || !sawIdr)
            {
                Console.Error.WriteLine($"H.264 check failed: bytes={totalH264Bytes}, key={gotKeyframe}, sps={sawSps}, pps={sawPps}, idr={sawIdr}");
                return 4;
            }
            Console.WriteLine($"[RemoteHost --self-test] H.264 OK: {w}x{h}, bytes={totalH264Bytes}, sps={sawSps}, pps={sawPps}, idr={sawIdr}");

            Console.WriteLine("[RemoteHost --self-test] 3/3 Checking Media Foundation AAC-LC MFT encoding...");
            using var aac = new MfAacEncoder();
            aac.Initialize(128000);
            var pcm = new byte[4096];
            var totalAacAus = 0;
            var totalAacBytes = 0;
            for (var c = 0; c < 120; c++)
            {
                if (c == 60)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }

                for (var s = 0; s < 1024; s++)
                {
                    var sample = (short)(Math.Sin((c * 1024 + s) * 2.0 * Math.PI * 440.0 / 48000.0) * 10000.0);
                    var off = s * 4;
                    pcm[off] = (byte)(sample & 0xFF);
                    pcm[off + 1] = (byte)((sample >> 8) & 0xFF);
                    pcm[off + 2] = pcm[off];
                    pcm[off + 3] = pcm[off + 1];
                }
                var aus = aac.EncodePcm16Stereo48k(pcm, pcm.Length, c * 21333L);
                foreach (var au in aus)
                {
                    totalAacAus++;
                    totalAacBytes += au.Length;
                }
            }

            if (totalAacAus == 0 || totalAacBytes == 0)
            {
                Console.Error.WriteLine($"AAC check failed: aus={totalAacAus}, bytes={totalAacBytes}");
                return 5;
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Console.WriteLine($"[RemoteHost --self-test] AAC OK: aus={totalAacAus}, bytes={totalAacBytes}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[RemoteHost --self-test] FAILED: {ex}");
            return 1;
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
