using System.Text.Json;
using GlintBox.Remote.Core.Models;

namespace GlintBox.Remote.Core.Ipc;

public sealed class RemoteHostIpcCommand
{
    public string Action { get; set; } = string.Empty; // update_settings, generate_pairing, disconnect_client, revoke_device, set_privacy_curtain, select_target, request_state, shutdown
    public RemoteDesktopSettings? Settings { get; set; }
    public string? DeviceId { get; set; }
    public string? TargetId { get; set; }
    public bool? Flag { get; set; }
    public PairedRemoteDevice? TrustedDevice { get; set; }
}

public sealed class RemoteHostIpcEvent
{
    public string Event { get; set; } = string.Empty; // ready, state_changed, pairing_offer, trusted_devices_changed, targets_changed, log, error
    public string? HostId { get; set; }
    public string? HostName { get; set; }
    public string? CertFingerprintSha256 { get; set; }
    public List<string>? LanIps { get; set; }
    public ActiveSessionStatus? Status { get; set; }
    public RemotePairingOffer? PairingOffer { get; set; }
    public List<PairedRemoteDevice>? TrustedDevices { get; set; }
    public List<PairedRemoteHost>? PairedHosts { get; set; }
    public List<DisplayTargetInfo>? Targets { get; set; }
    public string? Message { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string SerializeEvent(RemoteHostIpcEvent ev) =>
        JsonSerializer.Serialize(ev, JsonOpts);

    public static RemoteHostIpcEvent? DeserializeEvent(string jsonLine) =>
        JsonSerializer.Deserialize<RemoteHostIpcEvent>(jsonLine, JsonOpts);

    public static string SerializeCommand(RemoteHostIpcCommand cmd) =>
        JsonSerializer.Serialize(cmd, JsonOpts);

    public static RemoteHostIpcCommand? DeserializeCommand(string jsonLine) =>
        JsonSerializer.Deserialize<RemoteHostIpcCommand>(jsonLine, JsonOpts);
}
