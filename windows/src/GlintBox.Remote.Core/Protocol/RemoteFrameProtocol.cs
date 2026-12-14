using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace GlintBox.Remote.Core.Protocol;

public enum RemoteFrameType : byte
{
    AuthChallenge = 0x01,
    AuthResponse = 0x02,
    AuthResult = 0x03,

    VideoConfig = 0x10,
    VideoFrame = 0x11,
    VideoRequestKeyframe = 0x12,

    AudioConfig = 0x20,
    AudioFrame = 0x21,

    InputMouse = 0x30,
    InputKey = 0x31,
    InputText = 0x32,
    InputReleaseAll = 0x33,

    ClipboardText = 0x40,
    ControlCommand = 0x50,
    HostStateUpdate = 0x51,

    Ping = 0x60,
    Pong = 0x61
}

public readonly record struct RemoteFrame(RemoteFrameType Type, byte Flags, byte[] Payload);

public static class RemoteFrameProtocol
{
    public const int HeaderSize = 8;
    public const int MaxPayloadBytes = 8 * 1024 * 1024;
    public const int MaxClipboardBytes = 512 * 1024;
    public const byte VideoFlagKeyframe = 0x01;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static byte[] EncodeFrame(RemoteFrameType type, byte flags, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new InvalidOperationException($"Payload exceeds max {MaxPayloadBytes} bytes: {payload.Length}");
        }

        var buf = new byte[HeaderSize + payload.Length];
        buf[0] = (byte)type;
        buf[1] = flags;
        buf[2] = 0;
        buf[3] = 0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), payload.Length);
        payload.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    public static byte[] EncodeJson<T>(RemoteFrameType type, T message, byte flags = 0)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, JsonOpts);
        return json;
    }

    public static T? DecodeJson<T>(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<T>(payload, JsonOpts);

    public static byte[] EncodeVideoPayload(long ptsUs, bool isKeyframe, ReadOnlySpan<byte> annexBData)
    {
        var payload = new byte[9 + annexBData.Length];
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(0, 8), ptsUs);
        payload[8] = isKeyframe ? VideoFlagKeyframe : (byte)0;
        annexBData.CopyTo(payload.AsSpan(9));
        return payload;
    }

    public static (long PtsUs, bool IsKeyframe, ReadOnlyMemory<byte> AnnexBData) DecodeVideoPayload(byte[] payload)
    {
        if (payload.Length < 9) throw new InvalidDataException("Video payload too short");
        var ptsUs = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
        var isKeyframe = (payload[8] & VideoFlagKeyframe) != 0;
        return (ptsUs, isKeyframe, payload.AsMemory(9));
    }

    public static byte[] EncodeAudioPayload(long ptsUs, ReadOnlySpan<byte> rawAacAu)
    {
        var payload = new byte[8 + rawAacAu.Length];
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(0, 8), ptsUs);
        rawAacAu.CopyTo(payload.AsSpan(8));
        return payload;
    }

    public static (long PtsUs, ReadOnlyMemory<byte> RawAacAu) DecodeAudioPayload(byte[] payload)
    {
        if (payload.Length < 8) throw new InvalidDataException("Audio payload too short");
        var ptsUs = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(0, 8));
        return (ptsUs, payload.AsMemory(8));
    }

    public static async Task WriteFrameAsync(Stream stream, RemoteFrameType type, byte flags, byte[] payload, CancellationToken ct)
    {
        var wire = EncodeFrame(type, flags, payload);
        await stream.WriteAsync(wire, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<RemoteFrame?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        var type = (RemoteFrameType)header[0];
        var flags = header[1];
        var len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
        if (len < 0 || len > MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid remote frame length: {len}");
        }

        var payload = len == 0 ? Array.Empty<byte>() : new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
        {
            return null;
        }

        return new RemoteFrame(type, flags, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return offset == 0 ? false : throw new EndOfStreamException("Unexpected EOF while reading remote frame");
            }
            offset += n;
        }
        return true;
    }
}

public sealed class PrioritizedFrameWriter : IDisposable
{
    private readonly object _lock = new();
    private readonly Queue<RemoteFrame> _highPriorityQueue = new();
    private readonly Queue<RemoteFrame> _videoQueue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private long _queuedVideoBytes;
    private bool _completed;

    public int DroppedNonKeyframeCount { get; private set; }
    public int QueuedVideoCount { get { lock (_lock) return _videoQueue.Count; } }
    public long QueuedVideoBytes { get { lock (_lock) return _queuedVideoBytes; } }
    public event Action? VideoQueueDrained;

    public void Enqueue(RemoteFrameType type, byte flags, byte[] payload)
    {
        lock (_lock)
        {
            if (_completed) return;

            var frame = new RemoteFrame(type, flags, payload);
            if (type == RemoteFrameType.VideoFrame)
            {
                var isKeyframe = (flags & RemoteFrameProtocol.VideoFlagKeyframe) != 0;
                if (!isKeyframe && _videoQueue.Count >= 2)
                {
                    var kept = new Queue<RemoteFrame>(_videoQueue.Count);
                    while (_videoQueue.TryDequeue(out var existing))
                    {
                        var keep = existing.Type != RemoteFrameType.VideoFrame ||
                                   (existing.Flags & RemoteFrameProtocol.VideoFlagKeyframe) != 0;
                        if (keep)
                        {
                            kept.Enqueue(existing);
                        }
                        else
                        {
                            _queuedVideoBytes = Math.Max(0L, _queuedVideoBytes - existing.Payload.Length);
                            DroppedNonKeyframeCount++;
                        }
                    }
                    while (kept.TryDequeue(out var k))
                    {
                        _videoQueue.Enqueue(k);
                    }
                }
                _videoQueue.Enqueue(frame);
                _queuedVideoBytes += payload.Length;
            }
            else if (type == RemoteFrameType.VideoConfig)
            {
                _videoQueue.Enqueue(frame);
                _queuedVideoBytes += payload.Length;
            }
            else
            {
                _highPriorityQueue.Enqueue(frame);
            }

            _signal.Release();
        }
    }

    public void Complete()
    {
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            _signal.Release();
        }
    }

    public bool TryDequeueNext(out RemoteFrame frame)
    {
        lock (_lock)
        {
            if (_highPriorityQueue.TryDequeue(out frame)) return true;
            if (_videoQueue.TryDequeue(out frame))
            {
                _queuedVideoBytes = Math.Max(0L, _queuedVideoBytes - frame.Payload.Length);
                return true;
            }
            frame = default;
            return false;
        }
    }

    public async Task WriteLoopAsync(Stream stream, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);
            while (TryDequeueNext(out var frame))
            {
                var bytes = RemoteFrameProtocol.EncodeFrame(frame.Type, frame.Flags, frame.Payload);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                bool highEmpty;
                bool videoDrained;
                lock (_lock)
                {
                    highEmpty = _highPriorityQueue.Count == 0;
                    videoDrained = _videoQueue.Count == 0;
                }
                if (highEmpty && videoDrained)
                {
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                if (frame.Type == RemoteFrameType.VideoFrame && videoDrained)
                {
                    try { VideoQueueDrained?.Invoke(); } catch { }
                }
            }

            lock (_lock)
            {
                if (_completed && _highPriorityQueue.Count == 0 && _videoQueue.Count == 0)
                {
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        Complete();
        _signal.Dispose();
    }
}
