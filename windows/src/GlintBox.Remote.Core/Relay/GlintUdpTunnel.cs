using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using GlintBox.Remote.Core.Models;

namespace GlintBox.Remote.Core.Relay;

internal static class WinMmTimerPeriod
{
    private static readonly object Lock = new();
    private static int _refCount;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);

    public static void Acquire()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Lock)
        {
            if (++_refCount == 1)
            {
                try { _ = TimeBeginPeriod(1); } catch { }
            }
        }
    }

    public static void Release()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Lock)
        {
            if (_refCount <= 0)
            {
                _refCount = 0;
                return;
            }
            if (--_refCount == 0)
            {
                try { _ = TimeEndPeriod(1); } catch { }
            }
        }
    }
}

public static class GlintUdpProtocol
{
    public const byte Magic0 = 0x47; // 'G'
    public const byte Magic1 = 0x55; // 'U'
    public const int HeaderSize = 24;
    public const int Mss = 1176;
    public const int MaxPacketSize = HeaderSize + Mss; // 1200

    public const byte TypePunch = 0x01;
    public const byte TypePunchAck = 0x02;
    public const byte TypeData = 0x10;
    public const byte TypeAck = 0x11;
    public const byte TypePing = 0x12;
    public const byte TypeClose = 0x13;

    public static uint ComputeConnId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return 0;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.Trim()));
        return BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(0, 4));
    }

    public static int SeqDiff(uint a, uint b) => unchecked((int)(a - b));

    public static byte[] BuildPacket(
        byte type,
        uint connId,
        uint seq,
        uint ack,
        uint sackMask,
        ushort recvWin,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > Mss)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload {payload.Length} exceeds MSS {Mss}");
        }

        var packet = new byte[HeaderSize + payload.Length];
        WriteHeader(packet, type, connId, seq, ack, sackMask, recvWin, (ushort)payload.Length);
        if (!payload.IsEmpty)
        {
            payload.CopyTo(packet.AsSpan(HeaderSize));
        }
        return packet;
    }

    public static void WriteHeader(
        Span<byte> dst,
        byte type,
        uint connId,
        uint seq,
        uint ack,
        uint sackMask,
        ushort recvWin,
        ushort payloadLen)
    {
        dst[0] = Magic0;
        dst[1] = Magic1;
        dst[2] = type;
        dst[3] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(dst[4..8], connId);
        BinaryPrimitives.WriteUInt32BigEndian(dst[8..12], seq);
        BinaryPrimitives.WriteUInt32BigEndian(dst[12..16], ack);
        BinaryPrimitives.WriteUInt32BigEndian(dst[16..20], sackMask);
        BinaryPrimitives.WriteUInt16BigEndian(dst[20..22], recvWin);
        BinaryPrimitives.WriteUInt16BigEndian(dst[22..24], payloadLen);
    }

    public static bool TryParseHeader(
        ReadOnlySpan<byte> src,
        out byte type,
        out uint connId,
        out uint seq,
        out uint ack,
        out uint sackMask,
        out ushort recvWin,
        out ushort payloadLen)
    {
        type = 0;
        connId = 0;
        seq = 0;
        ack = 0;
        sackMask = 0;
        recvWin = 0;
        payloadLen = 0;

        if (src.Length < HeaderSize) return false;
        if (src[0] != Magic0 || src[1] != Magic1) return false;

        type = src[2];
        connId = BinaryPrimitives.ReadUInt32BigEndian(src[4..8]);
        seq = BinaryPrimitives.ReadUInt32BigEndian(src[8..12]);
        ack = BinaryPrimitives.ReadUInt32BigEndian(src[12..16]);
        sackMask = BinaryPrimitives.ReadUInt32BigEndian(src[16..20]);
        recvWin = BinaryPrimitives.ReadUInt16BigEndian(src[20..22]);
        payloadLen = BinaryPrimitives.ReadUInt16BigEndian(src[22..24]);

        return payloadLen <= Mss && HeaderSize + payloadLen <= src.Length;
    }
}

/// <summary>
/// Connection-oriented, SACK + Fast-Retransmit + Adaptive RTO reliable UDP transport
/// designed to carry TLS 1.3 frames smoothly over NAT-punched IPv4 UDP links.
/// </summary>
public sealed class GlintUdpTunnel : IDisposable
{
    private const int InitialCwnd = 24;
    private const int MinCwnd = 12;
    private const int MaxCwnd = 128;
    private const int InitialRtoMs = 150;
    private const int MinRtoMs = 25;
    private const int MaxRtoMs = 350;
    private const int TimerIntervalMs = 8;
    private const long MinTlpMs = 25;
    private const long MaxTlpMs = 75;
    private const double PaceBucketCapacity = 10.0;
    private const double PacePacketsPerMs = 6.0;
    private const int PingIntervalMs = 4000;
    private const int DeadPeerTimeoutMs = 25000;
    private const int MaxRecvPackets = 512;

    private sealed class SentSegment
    {
        public required uint Seq { get; init; }
        public required byte[] Data { get; init; }
        public required long FirstSentMs { get; init; }
        public long LastSentMs { get; set; }
        public int CurrentRtoMs { get; set; }
        public int TxCount { get; set; }
        public int FastAckSkips { get; set; }
    }

    private readonly object _lock = new();
    private readonly object _paceLock = new();
    private readonly uint _connId;
    private readonly Func<byte[], int, ValueTask> _sendRawAsync;
    private readonly Action? _onClosedCallback;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Channel<byte[]> _readChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = false,
        SingleWriter = false
    });

    // Send state
    private readonly Dictionary<uint, SentSegment> _unacked = new();
    private readonly Queue<uint> _sendOrder = new();
    private readonly List<TaskCompletionSource<bool>> _sendWaiters = new();
    private uint _nextSendSeq = 1;
    private uint _lastObservedAck;
    private double _cwnd = InitialCwnd;
    private ushort _peerRecvWin = 512;
    private long _lastCwndCutMs;
    private long _lastAckAdvanceMs;
    private bool _hasRttSample;
    private double _srttMs;
    private double _rttVarMs;
    private int _rtoMs = InitialRtoMs;
    private bool _wasCongestedInFlight;
    private double _paceTokens = PaceBucketCapacity;
    private long _lastPaceRefillMs;

    // Receive state
    private readonly Dictionary<uint, byte[]> _ooo = new();
    private uint _recvNextSeq = 1;
    private int _queuedReadSegments;
    private int _contiguousSinceLastAck;
    private uint _oooAckBaseSeq;
    private int _oooPacketsForBase;
    private uint _lastSentSackMask;
    private long _lastOooAckMs;
    private bool _ackDirty;
    private bool _peerClosed;
    private Exception? _fatalError;

    // Timing / lifecycle
    private long _lastTxMs;
    private long _lastRxMs;
    private long _txBytes;
    private long _rxBytes;
    private long _retransmits;
    private int _disposed;
    private readonly Task _timerTask;

    public uint ConnId => _connId;
    public bool IsClosed => Volatile.Read(ref _disposed) != 0 || _peerClosed || _fatalError is not null;
    public long TxBytes => Interlocked.Read(ref _txBytes);
    public long RxBytes => Interlocked.Read(ref _rxBytes);
    public long Retransmits => Interlocked.Read(ref _retransmits);
    public int CurrentRtoMs => Volatile.Read(ref _rtoMs);
    public int SmoothedRttMs { get { lock (_lock) return _hasRttSample ? (int)Math.Round(_srttMs) : 0; } }
    public int InFlightPackets { get { lock (_lock) return GetInFlightSpanLocked(); } }
    public event Action? InFlightDrained;

    public GlintUdpTunnel(
        uint connId,
        Func<byte[], int, ValueTask> sendRawAsync,
        Action? onClosed = null)
    {
        _connId = connId;
        _sendRawAsync = sendRawAsync ?? throw new ArgumentNullException(nameof(sendRawAsync));
        _onClosedCallback = onClosed;

        var now = Environment.TickCount64;
        _lastTxMs = now;
        _lastRxMs = now;
        _lastAckAdvanceMs = now;
        _lastPaceRefillMs = now;
        WinMmTimerPeriod.Acquire();
        _timerTask = Task.Run(TimerLoopAsync);
    }

    private int GetInFlightSpanLocked()
    {
        while (_sendOrder.TryPeek(out var head) && !_unacked.ContainsKey(head))
        {
            _sendOrder.Dequeue();
        }
        if (_sendOrder.Count == 0)
        {
            return 0;
        }
        var oldest = _sendOrder.Peek();
        return Math.Max(0, GlintUdpProtocol.SeqDiff(_nextSendSeq, oldest));
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return;

        var offset = 0;
        while (offset < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            var chunkLen = Math.Min(GlintUdpProtocol.Mss, buffer.Length - offset);
            var payload = buffer.Slice(offset, chunkLen).ToArray();
            offset += chunkLen;

            byte[] packet;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TaskCompletionSource<bool>? waiter = null;

                lock (_lock)
                {
                    if (_disposed != 0) throw new ObjectDisposedException(nameof(GlintUdpTunnel));
                    if (_fatalError is not null) throw new IOException("UDP tunnel faulted", _fatalError);
                    if (_peerClosed) throw new IOException("UDP tunnel closed by peer");

                    var inFlightSpan = GetInFlightSpanLocked();
                    var effectiveWin = Math.Max(1, Math.Min((int)_cwnd, _peerRecvWin == 0 ? 1 : (int)_peerRecvWin));
                    var maxSpan = Math.Min(effectiveWin, MaxRecvPackets - 16);
                    if (inFlightSpan < maxSpan && _unacked.Count < effectiveWin)
                    {
                        var now = Environment.TickCount64;
                        if (_unacked.Count == 0)
                        {
                            _lastAckAdvanceMs = now;
                        }

                        var seq = _nextSendSeq++;
                        _unacked[seq] = new SentSegment
                        {
                            Seq = seq,
                            Data = payload,
                            FirstSentMs = now,
                            LastSentMs = now,
                            CurrentRtoMs = _rtoMs,
                            TxCount = 1,
                            FastAckSkips = 0
                        };
                        _sendOrder.Enqueue(seq);
                        if (inFlightSpan + 1 >= 32)
                        {
                            _wasCongestedInFlight = true;
                        }

                        var ack = unchecked(_recvNextSeq - 1);
                        var sack = BuildSackMaskLocked(ack);
                        var rwin = BuildRecvWinLocked();
                        _ackDirty = false;
                        _contiguousSinceLastAck = 0;
                        _lastTxMs = now;

                        packet = GlintUdpProtocol.BuildPacket(
                            GlintUdpProtocol.TypeData,
                            _connId,
                            seq,
                            ack,
                            sack,
                            rwin,
                            payload);
                        break;
                    }

                    waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _sendWaiters.Add(waiter);
                }

                using var reg = ct.Register(() => waiter.TrySetCanceled(ct));
                await waiter.Task.ConfigureAwait(false);
            }

            Interlocked.Add(ref _txBytes, payload.Length);
            await SendRawSafeAsync(packet).ConfigureAwait(false);

            if (offset < buffer.Length)
            {
                bool shouldPaceDelay;
                lock (_paceLock)
                {
                    var nowPace = Environment.TickCount64;
                    var elapsed = Math.Max(0L, nowPace - _lastPaceRefillMs);
                    if (elapsed > 0)
                    {
                        _paceTokens = Math.Min(PaceBucketCapacity, _paceTokens + elapsed * PacePacketsPerMs);
                        _lastPaceRefillMs = nowPace;
                    }
                    _paceTokens -= 1.0;
                    shouldPaceDelay = _paceTokens < 0.0;
                    if (shouldPaceDelay)
                    {
                        _paceTokens = 0.0;
                        _lastPaceRefillMs = nowPace;
                    }
                }
                if (shouldPaceDelay)
                {
                    await Task.Delay(1, ct).ConfigureAwait(false);
                }
            }
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return 0;

        byte[] chunk;
        while (true)
        {
            if (_currentReadChunk is not null && _currentReadOffset < _currentReadChunk.Length)
            {
                var available = _currentReadChunk.Length - _currentReadOffset;
                var toCopy = Math.Min(available, buffer.Length);
                _currentReadChunk.AsSpan(_currentReadOffset, toCopy).CopyTo(buffer.Span);
                _currentReadOffset += toCopy;
                if (_currentReadOffset >= _currentReadChunk.Length)
                {
                    _currentReadChunk = null;
                    _currentReadOffset = 0;
                    Interlocked.Decrement(ref _queuedReadSegments);
                }
                return toCopy;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            try
            {
                if (!await _readChannel.Reader.WaitToReadAsync(linkedCts.Token).ConfigureAwait(false))
                {
                    lock (_lock)
                    {
                        if (_fatalError is not null && _disposed == 0)
                        {
                            throw new IOException("UDP tunnel closed with error", _fatalError);
                        }
                    }
                    return 0;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && _disposeCts.IsCancellationRequested)
            {
                return 0;
            }

            if (_readChannel.Reader.TryRead(out var next))
            {
                chunk = next;
                _currentReadChunk = chunk;
                _currentReadOffset = 0;
            }
        }
    }

    // Track partial read buffer (Stream.ReadAsync is called sequentially by SslStream/RemoteStream).
    private byte[]? _currentReadChunk;
    private int _currentReadOffset;

    public void OnDatagramReceived(ReadOnlySpan<byte> datagram)
    {
        if (!GlintUdpProtocol.TryParseHeader(
                datagram,
                out var type,
                out var connId,
                out var seq,
                out var ack,
                out var sackMask,
                out var recvWin,
                out var payloadLen))
        {
            return;
        }

        if (connId != _connId) return;

        var now = Environment.TickCount64;
        var fastRetransmits = new List<byte[]>();
        byte[]? immediateAck = null;
        var fireInFlightDrained = false;

        lock (_lock)
        {
            if (_disposed != 0) return;
            _lastRxMs = now;
            if (GlintUdpProtocol.SeqDiff(ack, _lastObservedAck) >= 0)
            {
                _peerRecvWin = recvWin;
            }

            // Process ACK + SACK on DATA, ACK, PING, CLOSE
            if (type is GlintUdpProtocol.TypeData or GlintUdpProtocol.TypeAck or GlintUdpProtocol.TypePing or GlintUdpProtocol.TypeClose)
            {
                fireInFlightDrained = ProcessAckAndSackLocked(ack, sackMask, now, fastRetransmits);
            }

            switch (type)
            {
                case GlintUdpProtocol.TypePunch:
                    // Late punch packet from peer: send an ACK to keep both sides aligned
                    break;

                case GlintUdpProtocol.TypeData:
                {
                    if (payloadLen == 0) break;
                    var payload = datagram.Slice(GlintUdpProtocol.HeaderSize, payloadLen).ToArray();
                    Interlocked.Add(ref _rxBytes, payloadLen);

                    var diff = GlintUdpProtocol.SeqDiff(seq, _recvNextSeq);
                    if (diff == 0)
                    {
                        var deliveredCount = 1;
                        if (_readChannel.Writer.TryWrite(payload))
                        {
                            Interlocked.Increment(ref _queuedReadSegments);
                        }
                        _recvNextSeq++;
                        while (_ooo.Remove(_recvNextSeq, out var buffered))
                        {
                            deliveredCount++;
                            if (_readChannel.Writer.TryWrite(buffered))
                            {
                                Interlocked.Increment(ref _queuedReadSegments);
                            }
                            _recvNextSeq++;
                        }

                        _oooPacketsForBase = 0;
                        _lastSentSackMask = 0;
                        _contiguousSinceLastAck++;
                        if (_contiguousSinceLastAck >= 2 || deliveredCount > 1)
                        {
                            immediateAck = BuildAckPacketLocked(GlintUdpProtocol.TypeAck, now);
                        }
                        else
                        {
                            _ackDirty = true;
                        }
                    }
                    else if (diff > 0 && diff < MaxRecvPackets)
                    {
                        _ooo.TryAdd(seq, payload);
                        if (_oooAckBaseSeq != _recvNextSeq)
                        {
                            _oooAckBaseSeq = _recvNextSeq;
                            _oooPacketsForBase = 0;
                            _lastSentSackMask = 0;
                        }
                        _oooPacketsForBase++;
                        var curSack = BuildSackMaskLocked(unchecked(_recvNextSeq - 1));
                        // Throttle redundant OOO duplicate ACKs so a single lost packet does not trigger an ACK storm
                        if (_oooPacketsForBase <= 3 ||
                            (curSack != _lastSentSackMask && (now - _lastOooAckMs) >= 2) ||
                            (_oooPacketsForBase % 2 == 0 && (now - _lastOooAckMs) >= 4))
                        {
                            immediateAck = BuildAckPacketLocked(GlintUdpProtocol.TypeAck, now);
                            _lastSentSackMask = curSack;
                            _lastOooAckMs = now;
                        }
                        else
                        {
                            _ackDirty = true;
                        }
                    }
                    else
                    {
                        // Duplicate packet (< _recvNextSeq): peer may have lost our ACK; ACK immediately
                        immediateAck = BuildAckPacketLocked(GlintUdpProtocol.TypeAck, now);
                    }
                    break;
                }

                case GlintUdpProtocol.TypePing:
                    immediateAck = BuildAckPacketLocked(GlintUdpProtocol.TypeAck, now);
                    break;

                case GlintUdpProtocol.TypeClose:
                    _peerClosed = true;
                    _readChannel.Writer.TryComplete();
                    ReleaseSendWaitersLocked();
                    break;
            }
        }

        if (fireInFlightDrained)
        {
            try { InFlightDrained?.Invoke(); } catch { }
        }

        if (immediateAck is not null)
        {
            _ = SendRawSafeAsync(immediateAck);
        }

        if (fastRetransmits.Count > 0)
        {
            foreach (var rtx in fastRetransmits)
            {
                _ = SendRawSafeAsync(rtx);
            }
        }
    }

    private bool ProcessAckAndSackLocked(uint ack, uint sackMask, long now, List<byte[]> fastRetransmits)
    {
        var newlyAcked = 0;
        while (_sendOrder.TryPeek(out var oldestSeq) && GlintUdpProtocol.SeqDiff(oldestSeq, ack) <= 0)
        {
            _sendOrder.Dequeue();
            if (_unacked.Remove(oldestSeq, out var seg))
            {
                newlyAcked++;
                if (seg.TxCount == 1)
                {
                    UpdateRttSampleLocked(now - seg.FirstSentMs);
                }
            }
        }

        // Remove any SACKed segments and compute maxSackedSeq
        uint maxSackedSeq = 0;
        var hasSack = false;
        if (sackMask != 0 && _unacked.Count > 0)
        {
            for (var bit = 0; bit < 32; bit++)
            {
                if (((sackMask >> bit) & 1u) == 0) continue;
                var sackedSeq = unchecked(ack + 2u + (uint)bit);
                if (!hasSack || GlintUdpProtocol.SeqDiff(sackedSeq, maxSackedSeq) > 0)
                {
                    maxSackedSeq = sackedSeq;
                    hasSack = true;
                }
                if (_unacked.Remove(sackedSeq, out var seg))
                {
                    newlyAcked++;
                    if (seg.TxCount == 1)
                    {
                        UpdateRttSampleLocked(now - seg.FirstSentMs);
                    }
                }
            }

            // Re-prune sendOrder head if SACK drained earlier entries
            while (_sendOrder.TryPeek(out var head) && !_unacked.ContainsKey(head))
            {
                _sendOrder.Dequeue();
            }
        }

        if (newlyAcked > 0)
        {
            if (_cwnd < 48)
            {
                _cwnd = Math.Min(MaxCwnd, _cwnd + 0.5 * newlyAcked);
            }
            else
            {
                _cwnd = Math.Min(MaxCwnd, _cwnd + newlyAcked / Math.Max(1.0, _cwnd));
            }
        }

        var ackAdvanced = GlintUdpProtocol.SeqDiff(ack, _lastObservedAck) > 0;
        if (ackAdvanced)
        {
            _lastObservedAck = ack;
            _lastAckAdvanceMs = now;
        }

        if (hasSack && _unacked.Count > 0)
        {
            var repeatCooldownMs = _hasRttSample
                ? Math.Max(20L, (long)Math.Ceiling(_srttMs * 1.1) + 10L)
                : 40L;
            var cwndCooldownMs = Math.Max(80L, _hasRttSample ? (long)_srttMs : 80L);

            foreach (var seq in _sendOrder)
            {
                if (fastRetransmits.Count >= 8) break;
                if (!_unacked.TryGetValue(seq, out var seg)) continue;
                if (GlintUdpProtocol.SeqDiff(seg.Seq, maxSackedSeq) >= 0) break;

                var relBit = GlintUdpProtocol.SeqDiff(seg.Seq, ack) - 2;
                uint aboveMask = relBit < 0
                    ? sackMask
                    : (relBit >= 31 ? 0u : (sackMask >> (relBit + 1)));
                var sackedAbove = BitOperations.PopCount(aboveMask);

                seg.FastAckSkips++;
                var cooldownOk = seg.TxCount == 1 || (now - seg.LastSentMs) >= repeatCooldownMs;
                if ((seg.FastAckSkips >= 2 || sackedAbove >= 2) && cooldownOk)
                {
                    seg.FastAckSkips = 0;
                    seg.LastSentMs = now;
                    seg.TxCount++;
                    Interlocked.Increment(ref _retransmits);

                    var curAck = unchecked(_recvNextSeq - 1);
                    var pkt = GlintUdpProtocol.BuildPacket(
                        GlintUdpProtocol.TypeData,
                        _connId,
                        seg.Seq,
                        curAck,
                        BuildSackMaskLocked(curAck),
                        BuildRecvWinLocked(),
                        seg.Data);
                    fastRetransmits.Add(pkt);
                    _lastTxMs = now;

                    if ((now - _lastCwndCutMs) >= cwndCooldownMs)
                    {
                        _cwnd = Math.Max(MinCwnd, _cwnd * 0.85);
                        _lastCwndCutMs = now;
                    }
                }
            }
        }

        var remainingSpan = GetInFlightSpanLocked();
        var shouldFireDrained = _wasCongestedInFlight && remainingSpan < 24;
        if (shouldFireDrained)
        {
            _wasCongestedInFlight = false;
        }

        if (newlyAcked > 0 || remainingSpan < Math.Min((int)_cwnd, MaxRecvPackets - 16))
        {
            ReleaseSendWaitersLocked();
        }

        return shouldFireDrained;
    }

    private void UpdateRttSampleLocked(long sampleMs)
    {
        if (sampleMs < 0 || sampleMs > 10_000) return;
        var s = Math.Max(1.0, (double)sampleMs);
        if (!_hasRttSample)
        {
            _hasRttSample = true;
            _srttMs = s;
            _rttVarMs = Math.Max(4.0, s * 0.5);
        }
        else
        {
            _rttVarMs = 0.75 * _rttVarMs + 0.25 * Math.Abs(_srttMs - s);
            _srttMs = 0.875 * _srttMs + 0.125 * s;
        }
        _rtoMs = Math.Clamp((int)Math.Round(_srttMs * 1.5 + 2.5 * _rttVarMs + 12.0), MinRtoMs, MaxRtoMs);
    }

    private uint BuildSackMaskLocked(uint ack)
    {
        if (_ooo.Count == 0) return 0;
        uint mask = 0;
        foreach (var seq in _ooo.Keys)
        {
            var bit = GlintUdpProtocol.SeqDiff(seq, ack) - 2;
            if (bit is >= 0 and < 32)
            {
                mask |= 1u << bit;
            }
        }
        return mask;
    }

    private ushort BuildRecvWinLocked()
    {
        var used = _ooo.Count + Volatile.Read(ref _queuedReadSegments);
        var free = Math.Max(0, MaxRecvPackets - used);
        return (ushort)Math.Clamp(free, 0, MaxRecvPackets);
    }

    private byte[] BuildAckPacketLocked(byte type, long now)
    {
        var ack = unchecked(_recvNextSeq - 1);
        _ackDirty = false;
        _contiguousSinceLastAck = 0;
        _lastTxMs = now;
        return GlintUdpProtocol.BuildPacket(
            type,
            _connId,
            0,
            ack,
            BuildSackMaskLocked(ack),
            BuildRecvWinLocked(),
            ReadOnlySpan<byte>.Empty);
    }

    private void ReleaseSendWaitersLocked()
    {
        if (_sendWaiters.Count == 0) return;
        foreach (var w in _sendWaiters)
        {
            w.TrySetResult(true);
        }
        _sendWaiters.Clear();
    }

    private void ReleaseSendWaiters()
    {
        lock (_lock)
        {
            ReleaseSendWaitersLocked();
        }
    }

    private async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TimerIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                var now = Environment.TickCount64;
                var toSend = new List<byte[]>();
                var deadTimeout = false;

                lock (_lock)
                {
                    if (_disposed != 0) break;

                    if (now - _lastRxMs >= DeadPeerTimeoutMs)
                    {
                        _fatalError ??= new TimeoutException("UDP P2P peer heartbeat timed out");
                        deadTimeout = true;
                    }
                    else
                    {
                        while (_sendOrder.TryPeek(out var head) && !_unacked.ContainsKey(head))
                        {
                            _sendOrder.Dequeue();
                        }

                        var cutApplied = false;
                        foreach (var seq in _sendOrder)
                        {
                            if (!_unacked.TryGetValue(seq, out var seg)) continue;
                            if (now - seg.LastSentMs >= seg.CurrentRtoMs)
                            {
                                seg.LastSentMs = now;
                                seg.CurrentRtoMs = Math.Min(MaxRtoMs, (int)(seg.CurrentRtoMs * 1.5) + 10);
                                seg.TxCount++;
                                seg.FastAckSkips = 0;
                                Interlocked.Increment(ref _retransmits);

                                var ack = unchecked(_recvNextSeq - 1);
                                toSend.Add(GlintUdpProtocol.BuildPacket(
                                    GlintUdpProtocol.TypeData,
                                    _connId,
                                    seg.Seq,
                                    ack,
                                    BuildSackMaskLocked(ack),
                                    BuildRecvWinLocked(),
                                    seg.Data));
                                _lastTxMs = now;
                                _ackDirty = false;
                                _contiguousSinceLastAck = 0;

                                if (!cutApplied && (now - _lastCwndCutMs) >= Math.Max(80, _rtoMs))
                                {
                                    _cwnd = Math.Max(MinCwnd, _cwnd * 0.75);
                                    _lastCwndCutMs = now;
                                    cutApplied = true;
                                }

                                if (toSend.Count >= 12) break;
                            }
                        }

                        // Tail Loss Probe (TLP): resend the oldest unacked blocker early instead of stalling for full RTO
                        if (toSend.Count == 0 && _sendOrder.TryPeek(out var oldestSeq) && _unacked.TryGetValue(oldestSeq, out var oldestSeg))
                        {
                            var baseTlpMs = _hasRttSample
                                ? Math.Clamp((long)Math.Round(_srttMs * 1.5 + 15.0), MinTlpMs, MaxTlpMs)
                                : 45L;
                            var effectiveTlpMs = oldestSeg.TxCount <= 2
                                ? baseTlpMs
                                : Math.Min(MaxRtoMs, baseTlpMs * oldestSeg.TxCount);
                            if ((now - oldestSeg.LastSentMs) >= effectiveTlpMs && (now - _lastAckAdvanceMs) >= effectiveTlpMs)
                            {
                                oldestSeg.LastSentMs = now;
                                oldestSeg.TxCount++;
                                oldestSeg.FastAckSkips = 0;
                                Interlocked.Increment(ref _retransmits);

                                var ack = unchecked(_recvNextSeq - 1);
                                toSend.Add(GlintUdpProtocol.BuildPacket(
                                    GlintUdpProtocol.TypeData,
                                    _connId,
                                    oldestSeg.Seq,
                                    ack,
                                    BuildSackMaskLocked(ack),
                                    BuildRecvWinLocked(),
                                    oldestSeg.Data));
                                _lastTxMs = now;
                                _ackDirty = false;
                                _contiguousSinceLastAck = 0;

                                if (oldestSeg.TxCount > 2 && (now - _lastCwndCutMs) >= Math.Max(80, _rtoMs))
                                {
                                    _cwnd = Math.Max(MinCwnd, _cwnd * 0.85);
                                    _lastCwndCutMs = now;
                                }
                            }
                        }

                        if (_ackDirty)
                        {
                            toSend.Add(BuildAckPacketLocked(GlintUdpProtocol.TypeAck, now));
                        }
                        else if (now - _lastTxMs >= PingIntervalMs)
                        {
                            toSend.Add(BuildAckPacketLocked(GlintUdpProtocol.TypePing, now));
                        }
                    }
                }

                if (deadTimeout)
                {
                    _readChannel.Writer.TryComplete(_fatalError);
                    ReleaseSendWaiters();
                    break;
                }

                foreach (var pkt in toSend)
                {
                    await SendRawSafeAsync(pkt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async ValueTask SendRawSafeAsync(byte[] packet)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            await _sendRawAsync(packet, packet.Length).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        WinMmTimerPeriod.Release();

        byte[] closePkt;
        lock (_lock)
        {
            closePkt = BuildAckPacketLocked(GlintUdpProtocol.TypeClose, Environment.TickCount64);
            ReleaseSendWaitersLocked();
        }

        _readChannel.Writer.TryComplete();
        try
        {
            _ = _sendRawAsync(closePkt, closePkt.Length);
        }
        catch
        {
        }

        try { _disposeCts.Cancel(); } catch { }
        try { _onClosedCallback?.Invoke(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
    }
}

/// <summary>
/// Stream adapter wrapping GlintUdpTunnel so SslStream can run TLS 1.3 natively over UDP P2P.
/// </summary>
public sealed class GlintUdpStream : Stream
{
    private readonly GlintUdpTunnel _tunnel;
    private readonly IDisposable? _extraOwner;
    private int _disposed;

    public GlintUdpStream(GlintUdpTunnel tunnel, IDisposable? extraOwner = null)
    {
        _tunnel = tunnel ?? throw new ArgumentNullException(nameof(tunnel));
        _extraOwner = extraOwner;
    }

    public GlintUdpTunnel Tunnel => _tunnel;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _tunnel.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _tunnel.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        _tunnel.WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(_tunnel.WriteAsync(buffer, cancellationToken));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _tunnel.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
        {
            _tunnel.Dispose();
            try { _extraOwner?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

public sealed class UdpHolePunchResult : IDisposable
{
    public required UdpClient Udp { get; init; }
    public required GlintUdpTunnel Tunnel { get; init; }
    public required GlintUdpStream Stream { get; init; }
    public required IPEndPoint RemoteEndPoint { get; init; }

    public void Dispose()
    {
        Stream.Dispose();
        try { Udp.Dispose(); } catch { }
    }
}

public static class UdpHolePunchClient
{
    public static async Task<UdpHolePunchResult?> TryConnectAsync(
        UdpClient udp,
        string sessionId,
        string? peerUdpEndpoint,
        string punchCookie,
        TimeSpan timeout,
        CancellationToken ct = default,
        IReadOnlyList<string>? extraPeerEndpoints = null)
    {
        if (string.IsNullOrWhiteSpace(punchCookie))
        {
            return null;
        }

        var rawCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(peerUdpEndpoint)) rawCandidates.Add(peerUdpEndpoint);
        if (extraPeerEndpoints is not null) rawCandidates.AddRange(extraPeerEndpoints);

        var candidateEps = new List<IPEndPoint>();
        var seenEps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawEp in rawCandidates)
        {
            if (!RelayEndpointHelper.TryParseHostPort(rawEp, out var host, out var port, out _)) continue;
            if (port is <= 0 or > 65535) continue;

            try
            {
                IPAddress? resolvedIp = null;
                if (IPAddress.TryParse(host, out var ip))
                {
                    if (ip.AddressFamily == udp.Client.AddressFamily)
                    {
                        resolvedIp = ip;
                    }
                }
                else
                {
                    var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                    resolvedIp = addrs.FirstOrDefault(a => a.AddressFamily == udp.Client.AddressFamily)
                                 ?? addrs.FirstOrDefault();
                }

                if (resolvedIp is not null)
                {
                    var ep = new IPEndPoint(resolvedIp, port);
                    if (seenEps.Add(ep.ToString()))
                    {
                        candidateEps.Add(ep);
                    }
                }
            }
            catch
            {
            }
        }

        if (candidateEps.Count == 0)
        {
            return null;
        }

        RelayWireClient.DisableWindowsUdpConnReset(udp);

        var connId = GlintUdpProtocol.ComputeConnId(sessionId);
        var cookieBytes = Encoding.UTF8.GetBytes(punchCookie.Trim());
        var punchPacket = GlintUdpProtocol.BuildPacket(
            GlintUdpProtocol.TypePunch, connId, 0, 0, 0, 512, cookieBytes);
        var punchAckPacket = GlintUdpProtocol.BuildPacket(
            GlintUdpProtocol.TypePunchAck, connId, 0, 0, 0, 512, cookieBytes);

        using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        punchCts.CancelAfter(timeout);

        IPEndPoint? lockedRemoteEp = null;
        var epLock = new object();
        byte[]? initialDataPacket = null;
        var gotPunch = false;
        var gotPunchAck = false;

        using var senderCts = CancellationTokenSource.CreateLinkedTokenSource(punchCts.Token);
        var sendLoopTask = Task.Run(async () =>
        {
            try
            {
                while (!senderCts.IsCancellationRequested)
                {
                    IPEndPoint? locked;
                    lock (epLock) locked = lockedRemoteEp;
                    if (locked is not null)
                    {
                        await udp.SendAsync(punchPacket, locked, senderCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var candidate in candidateEps)
                        {
                            await udp.SendAsync(punchPacket, candidate, senderCts.Token).ConfigureAwait(false);
                        }
                    }
                    await Task.Delay(80, senderCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }, CancellationToken.None);

        try
        {
            while (!punchCts.IsCancellationRequested)
            {
                var recv = await udp.ReceiveAsync(punchCts.Token).ConfigureAwait(false);
                if (!GlintUdpProtocol.TryParseHeader(
                        recv.Buffer,
                        out var type,
                        out var pktConnId,
                        out _,
                        out _,
                        out _,
                        out _,
                        out var payloadLen))
                {
                    continue;
                }

                if (pktConnId != connId) continue;

                var payload = recv.Buffer.AsSpan(GlintUdpProtocol.HeaderSize, payloadLen);
                if (type == GlintUdpProtocol.TypePunch)
                {
                    if (!payload.SequenceEqual(cookieBytes)) continue;
                    gotPunch = true;
                    lock (epLock) lockedRemoteEp = recv.RemoteEndPoint;
                    await udp.SendAsync(punchAckPacket, recv.RemoteEndPoint, punchCts.Token).ConfigureAwait(false);
                    await udp.SendAsync(punchAckPacket, recv.RemoteEndPoint, punchCts.Token).ConfigureAwait(false);
                }
                else if (type == GlintUdpProtocol.TypePunchAck)
                {
                    if (!payload.SequenceEqual(cookieBytes)) continue;
                    gotPunchAck = true;
                    lock (epLock) lockedRemoteEp = recv.RemoteEndPoint;
                    // Echo PunchAck back so peer waiting for PunchAck unlocks too.
                    await udp.SendAsync(punchAckPacket, recv.RemoteEndPoint, punchCts.Token).ConfigureAwait(false);
                    break;
                }
                else if (type == GlintUdpProtocol.TypeData && gotPunch)
                {
                    // Peer already got our PunchAck and started sending TLS handshake bytes!
                    lock (epLock) lockedRemoteEp = recv.RemoteEndPoint;
                    initialDataPacket = recv.Buffer;
                    gotPunchAck = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            try { senderCts.Cancel(); } catch { }
            try { await sendLoopTask.ConfigureAwait(false); } catch { }
        }

        if (!gotPunchAck)
        {
            return null;
        }

        IPEndPoint verifiedRemoteEp;
        lock (epLock) verifiedRemoteEp = lockedRemoteEp ?? candidateEps[0];

        // Boost OS UDP socket buffers for high-bitrate 60fps video frames
        try
        {
            udp.Client.SendBufferSize = 1024 * 1024;
            udp.Client.ReceiveBufferSize = 1024 * 1024;
        }
        catch
        {
        }

        var loopCts = new CancellationTokenSource();
        var activeRemoteEp = verifiedRemoteEp;
        var tunnel = new GlintUdpTunnel(
            connId,
            async (pkt, len) => await udp.SendAsync(pkt.AsMemory(0, len), activeRemoteEp).ConfigureAwait(false),
            onClosed: () =>
            {
                try { loopCts.Cancel(); } catch { }
                try { loopCts.Dispose(); } catch { }
            });

        if (initialDataPacket is not null)
        {
            tunnel.OnDatagramReceived(initialDataPacket);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (!loopCts.IsCancellationRequested)
                {
                    var recv = await udp.ReceiveAsync(loopCts.Token).ConfigureAwait(false);
                    if (GlintUdpProtocol.TryParseHeader(recv.Buffer, out var pktType, out var pktConnId, out _, out _, out _, out _, out var plen)
                        && pktConnId == connId)
                    {
                        if (pktType == GlintUdpProtocol.TypePunch
                            && recv.Buffer.AsSpan(GlintUdpProtocol.HeaderSize, plen).SequenceEqual(cookieBytes))
                        {
                            // Peer hasn't received our PunchAck yet; echo PunchAck back.
                            _ = udp.SendAsync(punchAckPacket, punchAckPacket.Length, recv.RemoteEndPoint);
                        }
                        tunnel.OnDatagramReceived(recv.Buffer);
                    }
                }
            }
            catch
            {
                tunnel.Dispose();
            }
        }, CancellationToken.None);

        var stream = new GlintUdpStream(tunnel, extraOwner: udp);
        return new UdpHolePunchResult
        {
            Udp = udp,
            Tunnel = tunnel,
            Stream = stream,
            RemoteEndPoint = verifiedRemoteEp
        };
    }
}
