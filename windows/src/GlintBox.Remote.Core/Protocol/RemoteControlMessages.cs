using System.Text.Json.Serialization;

namespace GlintBox.Remote.Core.Protocol;

public sealed class AuthChallengeMessage
{
    public int ProtocolVersion { get; set; } = 1;
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string NonceBase64 { get; set; } = string.Empty;
    public string HostSignatureBase64 { get; set; } = string.Empty;
}

public sealed class AuthResponseMessage
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string PublicKeySpkiBase64 { get; set; } = string.Empty;
    public string? PairingToken { get; set; }
    public string ClientSignatureBase64 { get; set; } = string.Empty;
    public bool RequestControl { get; set; } = true;
    public string? PeerCertificateDerBase64 { get; set; }
    public string? PeerHostId { get; set; }
    public string? PeerHostName { get; set; }
    public int? PeerListenPort { get; set; }
    public List<string>? PeerLanIps { get; set; }
    public string? PeerRelayServer { get; set; }
    public string? PeerRelayToken { get; set; }
}

public sealed class AuthResultMessage
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool Paired { get; set; }
    public bool ControlGranted { get; set; }
    public bool AudioEnabled { get; set; }
    public bool ClipboardEnabled { get; set; }
    public bool PrivacyCurtainActive { get; set; }
    public string? TransportPath { get; set; }
    public bool IsRelayed { get; set; }
    public List<Models.DisplayTargetInfo> Targets { get; set; } = new();
    public string? ActiveTargetId { get; set; }
}

public sealed class VideoConfigMessage
{
    public string Codec { get; set; } = "video/avc";
    public int Width { get; set; }
    public int Height { get; set; }
    public int MaxFps { get; set; }
    public string TargetId { get; set; } = string.Empty;
}

public sealed class AudioConfigMessage
{
    public string Codec { get; set; } = "audio/mp4a-latm";
    public int SampleRate { get; set; } = 48000;
    public int Channels { get; set; } = 2;
    public string AudioSpecificConfigBase64 { get; set; } = string.Empty;
}

public sealed class InputMouseMessage
{
    public string Action { get; set; } = "move_rel"; // move_rel, move_abs, down, up, wheel
    public double X { get; set; }
    public double Y { get; set; }
    public int Button { get; set; } // 0=left, 1=right, 2=middle
    public int WheelDelta { get; set; }
}

public sealed class InputKeyMessage
{
    public string Action { get; set; } = "tap"; // down, up, tap, combo
    public int VirtualKey { get; set; }
    public List<int>? Modifiers { get; set; }
}

public sealed class InputTextMessage
{
    public long Seq { get; set; }
    public string Text { get; set; } = string.Empty;
}

public sealed class ClipboardMessage
{
    public string Text { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class ControlCommandMessage
{
    public string Command { get; set; } = string.Empty; // select_target, set_privacy_curtain, set_audio_muted, request_keyframe, disconnect, set_quality
    public string? TargetId { get; set; }
    public bool? Flag { get; set; }
    public int? IntValue { get; set; }
    public int? Fps { get; set; }
    public int? BitrateKbps { get; set; }
}

public sealed class HostStateMessage
{
    public bool PrivacyCurtainActive { get; set; }
    public bool DesktopLockedOrSecure { get; set; }
    public bool AudioEnabled { get; set; }
    public string? ActiveTargetId { get; set; }
    public string? ActiveTargetTitle { get; set; }
    public List<Models.DisplayTargetInfo> Targets { get; set; } = new();
    public string? Notice { get; set; }
    public bool TextInputFocused { get; set; }
    public long TextInputFocusSeq { get; set; }
}

public sealed class PingPongMessage
{
    public long ClientTimestampMs { get; set; }
    public long HostTimestampMs { get; set; }
}
