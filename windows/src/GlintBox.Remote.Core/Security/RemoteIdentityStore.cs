using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using GlintBox.Remote.Core.Models;

namespace GlintBox.Remote.Core.Security;

public sealed class RemoteIdentityStore : IDisposable
{
    private sealed class StoredHostIdentity
    {
        public string HostId { get; set; } = string.Empty;
        public string HostName { get; set; } = string.Empty;
        public string Pkcs12Base64 { get; set; } = string.Empty;
        public string SettingsJson { get; set; } = string.Empty;
    }

    private sealed class ActivePairingState
    {
        public required string Token { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly object _lock = new();
    private readonly string _dataDir;
    private readonly string _identityFilePath;
    private readonly string _devicesFilePath;
    private readonly string _settingsFilePath;
    private readonly string _pairedHostsFilePath;

    private X509Certificate2 _certificate;
    private List<PairedRemoteDevice> _devices = new();
    private List<PairedRemoteHost> _pairedHosts = new();
    private RemoteDesktopSettings _settings = new();
    private ActivePairingState? _activePairing;

    public string DataDirectory => _dataDir;
    public string HostId { get; private set; }
    public string HostName { get; private set; }
    public string CertFingerprintSha256 { get; private set; }
    public X509Certificate2 HostCertificate => _certificate;

    public RemoteIdentityStore(string? customDataDir = null)
    {
        _dataDir = string.IsNullOrWhiteSpace(customDataDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlintBox", "remote")
            : customDataDir;
        Directory.CreateDirectory(_dataDir);

        _identityFilePath = Path.Combine(_dataDir, "host-identity.bin");
        _devicesFilePath = Path.Combine(_dataDir, "trusted-devices.bin");
        _settingsFilePath = Path.Combine(_dataDir, "remote-settings.json");
        _pairedHostsFilePath = Path.Combine(_dataDir, "paired-hosts.json");

        HostId = string.Empty;
        HostName = Environment.MachineName;
        CertFingerprintSha256 = string.Empty;
        _certificate = LoadOrCreateIdentity();
        LoadTrustedDevices();
        LoadSettings();
        LoadPairedHosts();
    }

    private X509Certificate2 LoadOrCreateIdentity()
    {
        if (File.Exists(_identityFilePath))
        {
            try
            {
                var enc = File.ReadAllBytes(_identityFilePath);
                var plain = DpapiProtector.Unprotect(enc);
                var stored = JsonSerializer.Deserialize<StoredHostIdentity>(plain, JsonOpts);
                if (stored is not null && !string.IsNullOrWhiteSpace(stored.Pkcs12Base64))
                {
                    var pfxBytes = Convert.FromBase64String(stored.Pkcs12Base64);
                    var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, string.Empty, X509KeyStorageFlags.Exportable);
                    HostId = stored.HostId;
                    HostName = string.IsNullOrWhiteSpace(stored.HostName) ? Environment.MachineName : stored.HostName;
                    CertFingerprintSha256 = ComputeFingerprintSha256(cert.RawData);
                    if (string.IsNullOrWhiteSpace(HostId))
                    {
                        HostId = CertFingerprintSha256[..16];
                    }
                    return cert;
                }
            }
            catch
            {
                // Regenerate cleanly if DPAPI key or file was corrupted
            }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var hostIdBytes = RandomNumberGenerator.GetBytes(8);
        var hostId = Convert.ToHexString(hostIdBytes).ToLowerInvariant();
        var hostName = Environment.MachineName;

        var req = new CertificateRequest($"CN=GlintBox-Remote-{hostId}", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddYears(10);
        using var transientCert = req.CreateSelfSigned(notBefore, notAfter);
        var pfx = transientCert.Export(X509ContentType.Pfx, string.Empty);
        var loadedCert = X509CertificateLoader.LoadPkcs12(pfx, string.Empty, X509KeyStorageFlags.Exportable);

        HostId = hostId;
        HostName = hostName;
        CertFingerprintSha256 = ComputeFingerprintSha256(loadedCert.RawData);

        var toStore = new StoredHostIdentity
        {
            HostId = hostId,
            HostName = hostName,
            Pkcs12Base64 = Convert.ToBase64String(pfx)
        };
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(toStore, JsonOpts);
        WriteAtomicBytes(_identityFilePath, DpapiProtector.Protect(jsonBytes));
        return loadedCert;
    }

    public RemoteDesktopSettings GetSettings()
    {
        lock (_lock)
        {
            LoadSettings();
            return new RemoteDesktopSettings
            {
                Enabled = _settings.Enabled,
                ListenPort = _settings.ListenPort,
                DiscoveryPort = _settings.DiscoveryPort,
                AudioEnabled = _settings.AudioEnabled,
                ClipboardSyncEnabled = _settings.ClipboardSyncEnabled,
                PreventSleepWhenEnabled = _settings.PreventSleepWhenEnabled,
                DefaultPrivacyCurtain = _settings.DefaultPrivacyCurtain,
                PreferredMaxWidth = _settings.PreferredMaxWidth,
                PreferredMaxFps = _settings.PreferredMaxFps,
                TargetBitrateKbps = _settings.TargetBitrateKbps,
                RelayEnabled = _settings.RelayEnabled,
                RelayServerAddress = _settings.RelayServerAddress,
                RelayAccessToken = _settings.RelayAccessToken,
                AllowWanDirectIpv6 = _settings.AllowWanDirectIpv6,
                AllowWanUdpP2p = _settings.AllowWanUdpP2p,
                RelayAutoCapBitrate = _settings.RelayAutoCapBitrate,
                RelayMaxBitrateKbps = _settings.RelayMaxBitrateKbps
            };
        }
    }

    public void SaveSettings(RemoteDesktopSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            _settings = settings;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_settings, JsonOpts);
            WriteAtomicBytes(_settingsFilePath, bytes);
        }
    }

    private void LoadSettings()
    {
        if (!File.Exists(_settingsFilePath)) return;
        try
        {
            var json = File.ReadAllText(_settingsFilePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<RemoteDesktopSettings>(json, JsonOpts);
            if (parsed is not null) _settings = parsed;
        }
        catch
        {
        }
    }

    public IReadOnlyList<PairedRemoteDevice> GetTrustedDevices()
    {
        lock (_lock)
        {
            LoadTrustedDevices();
            return _devices.Select(CloneDevice).ToList();
        }
    }

    public PairedRemoteDevice? FindTrustedDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (_lock)
        {
            LoadTrustedDevices();
            var dev = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            return dev is null ? null : CloneDevice(dev);
        }
    }

    public PairedRemoteDevice AddOrUpdateTrustedDevice(string deviceId, string deviceName, string publicKeySpkiBase64, bool allowControl = true)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) throw new ArgumentException("DeviceId required", nameof(deviceId));
        var spkiBytes = Convert.FromBase64String(publicKeySpkiBase64);
        // Validate the key parses cleanly as ECDSA P-256 SPKI
        using var checkKey = ECDsa.Create();
        checkKey.ImportSubjectPublicKeyInfo(spkiBytes, out _);
        var fp = ComputeFingerprintSha256(spkiBytes);

        lock (_lock)
        {
            LoadTrustedDevices();
            var existing = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.DeviceName = string.IsNullOrWhiteSpace(deviceName) ? existing.DeviceName : deviceName.Trim();
                existing.PublicKeySpkiBase64 = publicKeySpkiBase64;
                existing.PublicKeyFingerprintSha256 = fp;
                existing.LastSeenAtUtc = DateTimeOffset.UtcNow;
                existing.AllowControl = allowControl;
                SaveTrustedDevicesLocked();
                return CloneDevice(existing);
            }

            var created = new PairedRemoteDevice
            {
                DeviceId = deviceId.Trim(),
                DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "Android 设备" : deviceName.Trim(),
                PublicKeySpkiBase64 = publicKeySpkiBase64,
                PublicKeyFingerprintSha256 = fp,
                PairedAtUtc = DateTimeOffset.UtcNow,
                LastSeenAtUtc = DateTimeOffset.UtcNow,
                AllowControl = allowControl
            };
            _devices.Add(created);
            SaveTrustedDevicesLocked();
            return CloneDevice(created);
        }
    }

    public void TouchDeviceLastSeen(string deviceId)
    {
        lock (_lock)
        {
            LoadTrustedDevices();
            var existing = _devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return;
            existing.LastSeenAtUtc = DateTimeOffset.UtcNow;
            SaveTrustedDevicesLocked();
        }
    }

    public bool RevokeTrustedDevice(string deviceId)
    {
        lock (_lock)
        {
            LoadTrustedDevices();
            var removed = _devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) SaveTrustedDevicesLocked();
            return removed;
        }
    }

    public RemotePairingOffer CreatePairingOffer(
        int port,
        IReadOnlyList<string> lanIps,
        TimeSpan? ttl = null,
        DateTimeOffset? nowUtc = null,
        string? relayServer = null,
        string? relayToken = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var expires = now.Add(ttl ?? TimeSpan.FromMinutes(2));
        var tokenBytes = RandomNumberGenerator.GetBytes(24);
        var token = ToBase64Url(tokenBytes);
        var shortCode = ComputeShortVerificationCode(CertFingerprintSha256, token);

        lock (_lock)
        {
            _activePairing = new ActivePairingState
            {
                Token = token,
                ExpiresAtUtc = expires
            };
        }

        return new RemotePairingOffer
        {
            HostId = HostId,
            HostName = HostName,
            CertFingerprintSha256 = CertFingerprintSha256,
            Token = token,
            ShortCode = shortCode,
            Port = port,
            LanIps = lanIps.ToList(),
            RelayServer = string.IsNullOrWhiteSpace(relayServer) ? null : relayServer.Trim(),
            RelayToken = string.IsNullOrWhiteSpace(relayToken) ? null : relayToken.Trim(),
            ExpiresAtUtc = expires
        };
    }

    public bool TryConsumePairingToken(string? token, DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        lock (_lock)
        {
            if (_activePairing is null) return false;
            if (now > _activePairing.ExpiresAtUtc)
            {
                _activePairing = null;
                return false;
            }

            var expected = Encoding.UTF8.GetBytes(_activePairing.Token);
            var actual = Encoding.UTF8.GetBytes(token.Trim());
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            {
                return false;
            }

            _activePairing = null;
            return true;
        }
    }

    public void InvalidatePairingOffer()
    {
        lock (_lock)
        {
            _activePairing = null;
        }
    }

    public static string ComputeShortVerificationCode(string certFingerprintSha256, string token)
    {
        var input = Encoding.UTF8.GetBytes($"{certFingerprintSha256.ToUpperInvariant()}:{token}");
        var digest = SHA256.HashData(input);
        var value = BitConverter.ToUInt32(digest, 0) % 1_000_000u;
        return value.ToString("D6");
    }

    public static string ComputeFingerprintSha256(byte[] rawBytes) =>
        Convert.ToHexString(SHA256.HashData(rawBytes));

    public string GetHostCertificateDerBase64() =>
        Convert.ToBase64String(_certificate.RawData);

    public string GetHostPublicKeySpkiBase64()
    {
        using var ecdsa = _certificate.GetECDsaPublicKey()
            ?? throw new InvalidOperationException("Host certificate lacks ECDSA public key");
        return Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
    }

    public static string? ExtractSpkiBase64FromCertificate(X509Certificate2 cert)
    {
        try
        {
            using var ecdsa = cert.GetECDsaPublicKey();
            return ecdsa is null ? null : Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());
        }
        catch
        {
            return null;
        }
    }

    public static bool TryParseAndVerifyPeerCertificate(
        string certDerBase64,
        string expectedSpkiBase64,
        out string certFingerprintSha256)
    {
        certFingerprintSha256 = string.Empty;
        try
        {
            var raw = Convert.FromBase64String(certDerBase64);
            var expectedSpki = Convert.FromBase64String(expectedSpkiBase64);
            using var cert = X509CertificateLoader.LoadCertificate(raw);
            using var ecdsa = cert.GetECDsaPublicKey();
            if (ecdsa is null) return false;
            var actualSpki = ecdsa.ExportSubjectPublicKeyInfo();
            if (!CryptographicOperations.FixedTimeEquals(actualSpki, expectedSpki))
            {
                return false;
            }
            certFingerprintSha256 = ComputeFingerprintSha256(cert.RawData);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<PairedRemoteHost> GetPairedHosts()
    {
        lock (_lock)
        {
            LoadPairedHosts();
            return _pairedHosts
                .OrderByDescending(h => h.LastConnectedUtc)
                .Select(ClonePairedHost)
                .ToList();
        }
    }

    public PairedRemoteHost UpsertPairedHost(PairedRemoteHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (string.IsNullOrWhiteSpace(host.HostId)) throw new ArgumentException("HostId required", nameof(host));

        lock (_lock)
        {
            LoadPairedHosts();
            var existing = _pairedHosts.FirstOrDefault(h => string.Equals(h.HostId, host.HostId, StringComparison.OrdinalIgnoreCase));
            var mergedIps = host.LanIps
                .Concat(existing?.LanIps ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var mergedIpv6s = (host.PublicIpv6s ?? new List<string>())
                .Concat(existing?.PublicIpv6s ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var next = new PairedRemoteHost
            {
                HostId = host.HostId.Trim(),
                HostName = string.IsNullOrWhiteSpace(host.HostName) ? (existing?.HostName ?? "Windows 电脑") : host.HostName.Trim(),
                CertFingerprintSha256 = string.IsNullOrWhiteSpace(host.CertFingerprintSha256)
                    ? (existing?.CertFingerprintSha256 ?? string.Empty)
                    : host.CertFingerprintSha256.Trim().ToUpperInvariant(),
                Port = host.Port is >= 1 and <= 65535 ? host.Port : (existing?.Port ?? 19789),
                LanIps = mergedIps,
                PublicIpv6s = mergedIpv6s,
                RelayServer = string.IsNullOrWhiteSpace(host.RelayServer) ? existing?.RelayServer : host.RelayServer.Trim(),
                RelayToken = string.IsNullOrWhiteSpace(host.RelayToken) ? existing?.RelayToken : host.RelayToken.Trim(),
                PairedAtUtc = existing?.PairedAtUtc ?? host.PairedAtUtc,
                LastConnectedUtc = host.LastConnectedUtc
            };

            if (existing is not null)
            {
                _pairedHosts.Remove(existing);
            }
            _pairedHosts.Insert(0, next);
            SavePairedHostsLocked();
            return ClonePairedHost(next);
        }
    }

    public void UpdatePairedHostEndpoint(string hostId, string primaryIp, int port)
    {
        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(primaryIp)) return;
        lock (_lock)
        {
            LoadPairedHosts();
            var existing = _pairedHosts.FirstOrDefault(h => string.Equals(h.HostId, hostId, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return;
            existing.Port = Math.Clamp(port, 1, 65535);
            existing.LanIps = new[] { primaryIp.Trim() }
                .Concat(existing.LanIps)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            SavePairedHostsLocked();
        }
    }

    public bool RemovePairedHost(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return false;
        lock (_lock)
        {
            LoadPairedHosts();
            var removed = _pairedHosts.RemoveAll(h => string.Equals(h.HostId, hostId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) SavePairedHostsLocked();
            return removed;
        }
    }

    private void LoadPairedHosts()
    {
        if (!File.Exists(_pairedHostsFilePath)) return;
        try
        {
            var json = File.ReadAllText(_pairedHostsFilePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<List<PairedRemoteHost>>(json, JsonOpts);
            if (parsed is not null) _pairedHosts = parsed;
        }
        catch
        {
            // Keep last known in-memory list on transient read/sharing error
        }
    }

    private void SavePairedHostsLocked()
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(_pairedHosts, JsonOpts);
        WriteAtomicBytes(_pairedHostsFilePath, jsonBytes);
    }

    private static PairedRemoteHost ClonePairedHost(PairedRemoteHost h) => new()
    {
        HostId = h.HostId,
        HostName = h.HostName,
        CertFingerprintSha256 = h.CertFingerprintSha256,
        Port = h.Port,
        LanIps = h.LanIps.ToList(),
        PublicIpv6s = (h.PublicIpv6s ?? new List<string>()).ToList(),
        RelayServer = h.RelayServer,
        RelayToken = h.RelayToken,
        PairedAtUtc = h.PairedAtUtc,
        LastConnectedUtc = h.LastConnectedUtc
    };

    public byte[] SignWithHostKeyDer(byte[] data)
    {
        using var ecdsa = _certificate.GetECDsaPrivateKey()
            ?? throw new InvalidOperationException("Host certificate lacks ECDSA private key");
        return ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    public static byte[] SignDer(ECDsa key, byte[] data) =>
        key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    public static bool VerifyDer(string publicKeySpkiBase64, byte[] data, byte[] derSignature)
    {
        try
        {
            var spki = Convert.FromBase64String(publicKeySpkiBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            return ecdsa.VerifyData(data, derSignature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    public static bool VerifyCertPublicKeyDer(X509Certificate2 cert, byte[] data, byte[] derSignature)
    {
        try
        {
            using var ecdsa = cert.GetECDsaPublicKey();
            return ecdsa is not null &&
                   ecdsa.VerifyData(data, derSignature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    private void LoadTrustedDevices()
    {
        if (!File.Exists(_devicesFilePath)) return;
        try
        {
            var enc = File.ReadAllBytes(_devicesFilePath);
            var plain = DpapiProtector.Unprotect(enc);
            var parsed = JsonSerializer.Deserialize<List<PairedRemoteDevice>>(plain, JsonOpts);
            if (parsed is not null) _devices = parsed;
        }
        catch
        {
            // Keep last known in-memory list on transient read/sharing error
        }
    }

    private void SaveTrustedDevicesLocked()
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(_devices, JsonOpts);
        WriteAtomicBytes(_devicesFilePath, DpapiProtector.Protect(jsonBytes));
    }

    private static PairedRemoteDevice CloneDevice(PairedRemoteDevice d) => new()
    {
        DeviceId = d.DeviceId,
        DeviceName = d.DeviceName,
        PublicKeySpkiBase64 = d.PublicKeySpkiBase64,
        PublicKeyFingerprintSha256 = d.PublicKeyFingerprintSha256,
        PairedAtUtc = d.PairedAtUtc,
        LastSeenAtUtc = d.LastSeenAtUtc,
        AllowControl = d.AllowControl
    };

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void WriteAtomicBytes(string targetPath, byte[] bytes)
    {
        var tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, targetPath, overwrite: true);
    }

    public void Dispose()
    {
        _certificate.Dispose();
    }
}
