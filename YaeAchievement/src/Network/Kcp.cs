using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using PacketDotNet;
using YaeAchievement.Utilities;

namespace YaeAchievement.Network;

[StructLayout(LayoutKind.Sequential)]
internal struct KcpHeader {

    public uint Conv;
    public uint Token;
    public byte Cmd;
    public byte Frg;
    public ushort Wnd;
    public uint Ts;
    public uint Sn;
    public uint Una;
    public int Len;
    public uint Checksum;

}

internal sealed class KcpPacketHandler {

    private const byte CmdPush = 0x51, CmdAck = 0x52, CmdWindowProbe = 0x53, CmdWindowSize = 0x54;

    private const int ReceiveWindow = 256; // A byte-sized Frg can describe up to 256 segments.
    private const int MaxDatagramBytes = ushort.MaxValue;
    private const int MaxQueuedMessages = 256;
    private const int MaxQueuedBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FragmentLifetime = TimeSpan.FromSeconds(30);

    private readonly record struct Fragment(byte Remaining, byte[] Data, long ReceivedAt);
    private readonly record struct RecoveryPoint(uint Sn, byte Remaining, long FirstSeen);

    private readonly Lock _sync = new();
    private readonly TimeProvider _clock;
    private readonly Dictionary<uint, Fragment> _pending = new();
    private readonly Queue<KeyValuePair<uint, byte[]>> _ready = new();
    private uint _conv, _token, _nextSn;
    private int _queuedBytes;
    private long _lastSweep;
    private RecoveryPoint? _outsideWindow;

    public KcpPacketHandler() : this(0, 0) { }

    public KcpPacketHandler(uint conv, uint token, uint firstSequence = 0, TimeProvider? clock = null) {
        _conv = conv;
        _token = token;
        _nextSn = firstSequence;
        _clock = clock ?? TimeProvider.System;
        _lastSweep = _clock.GetTimestamp();
    }

    public uint Conv {
        get { lock (_sync) return _conv; }
        set {
            lock (_sync) {
                if (_conv != value) ResetSession(value, _token, 0);
            }
        }
    }

    public uint Token {
        get { lock (_sync) return _token; }
        set {
            lock (_sync) {
                if (_token != value) ResetSession(_conv, value, 0);
            }
        }
    }

    public void Reset(uint conv, uint token, uint firstSequence = 0) {
        lock (_sync) {
            ResetSession(conv, token, firstSequence);
        }
    }

    private void ResetSession(uint conv, uint token, uint firstSequence) {
        _conv = conv;
        _token = token;
        _nextSn = firstSequence;
        _pending.Clear();
        _outsideWindow = null;
        _ready.Clear();
        _queuedBytes = 0;
        _lastSweep = _clock.GetTimestamp();
    }

    public void Receive(UdpPacket rawPacket) {
        ArgumentNullException.ThrowIfNull(rawPacket);
        ReadOnlySpan<byte> segments = rawPacket.PayloadData;
        lock (_sync) {
            if (!IsValidDatagram(segments)) {
                return;
            }
            var now = _clock.GetTimestamp();
            while (!segments.IsEmpty) {
                var header = MemoryMarshal.Read<KcpHeader>(segments);
                if (header.Cmd == CmdPush) {
                    BufferFragment(header.Sn, header.Frg, segments.Slice(sizeof(KcpHeader), header.Len), now);
                }
                segments = segments[(sizeof(KcpHeader) + header.Len)..];
            }
            ExpireFragments(now);
        }
    }

    public bool TryDequeue([NotNullWhen(true)] out Packet? packet) {
        lock (_sync) {
            ExpireFragments(_clock.GetTimestamp());
            while (_ready.TryDequeue(out var msg)) {
                _queuedBytes -= msg.Value.Length;
                QueueCompleteMessages();
                if (msg.Value.Length >= 12) {
                    packet = new Packet(msg.Value);
                    return true;
                }
                Log.Warn($"KCP {_conv}: skipping short message ending at SN {msg.Key} ({msg.Value.Length} bytes).");
            }
            packet = null;
            return false;
        }
    }

    private bool IsValidDatagram(ReadOnlySpan<byte> segments) {
        if (segments.IsEmpty || segments.Length > MaxDatagramBytes) {
            return false;
        }
        while (!segments.IsEmpty) {
            if (segments.Length < sizeof(KcpHeader)) {
                return false;
            }
            var header = MemoryMarshal.Read<KcpHeader>(segments);
            if (header.Conv != _conv || header.Token != _token) {
                return false;
            }
            if (header.Len < 0 || header.Len > segments.Length - sizeof(KcpHeader)) {
                return false;
            }
            if (header.Cmd != CmdPush && (header.Len != 0 || header.Cmd is not (CmdAck or CmdWindowProbe or CmdWindowSize))) {
                return false;
            }
            segments = segments[(sizeof(KcpHeader) + header.Len)..];
        }
        return true;
    }

    private void BufferFragment(uint sn, byte remaining, ReadOnlySpan<byte> payload, long now) {
        if (_outsideWindow.HasValue && unchecked((int)(sn - _nextSn)) >= ReceiveWindow) {
            // An expired gap can put this incoming fragment back inside the receive window.
            ExpireFragments(now);
        }
        var distance = unchecked((int)(sn - _nextSn));
        if (distance < 0) return; // Already delivered or skipped, including across SN wraparound.
        if (distance >= ReceiveWindow) {
            // Keep a boundary and a deadline even when all observed traffic is beyond the window.
            // No out-of-window payload is retained.
            if (_outsideWindow is not { } outside || unchecked((int)(sn - outside.Sn)) > 0) {
                _outsideWindow = new RecoveryPoint(sn, remaining, _outsideWindow?.FirstSeen ?? now);
            }
            return;
        }
        if (_pending.ContainsKey(sn)) return;
        _pending.Add(sn, new Fragment(remaining, payload.ToArray(), now));
        QueueCompleteMessages();
    }

    private bool TryMeasureMessage(uint start, out int fragmentCount, out int byteCount) {
        fragmentCount = byteCount = 0;
        if (!_pending.TryGetValue(start, out var first)) return false;
        fragmentCount = first.Remaining + 1;
        if (_pending.Count < fragmentCount) return false;

        byteCount = first.Data.Length;
        for (var i = 1; i < fragmentCount; i++) {
            var sn = start + (uint) i;
            if (!_pending.TryGetValue(sn, out var fragment)) return false;
            if (fragment.Remaining != first.Remaining - i) {
                _pending.Remove(sn);
                return false;
            }
            byteCount += fragment.Data.Length;
        }
        return true;
    }

    private void QueueCompleteMessages() {
        while (_ready.Count < MaxQueuedMessages && TryMeasureMessage(_nextSn, out var fragmentCount, out var byteCount)) {
            if (byteCount > MaxQueuedBytes - _queuedBytes) return;
            var message = TakeMessage(fragmentCount, byteCount);
            _nextSn = unchecked(_nextSn + (uint)fragmentCount);
            _ready.Enqueue(new KeyValuePair<uint, byte[]>(unchecked(_nextSn - 1), message));
            _queuedBytes += byteCount;
        }
        if (_outsideWindow is { } outside && unchecked((int)(outside.Sn - _nextSn)) < 0) {
            _outsideWindow = null;
        }
    }

    private byte[] TakeMessage(int fragmentCount, int byteCount) {
        if (fragmentCount == 1) {
            _pending.Remove(_nextSn, out var single);
            return single.Data;
        }

        var message = new byte[byteCount];
        var offset = 0;
        for (var i = 0; i < fragmentCount; i++) {
            _pending.Remove(unchecked(_nextSn + (uint)i), out var fragment);
            fragment.Data.CopyTo(message, offset);
            offset += fragment.Data.Length;
        }
        return message;
    }

    private void ExpireFragments(long now) {
        if (_clock.GetElapsedTime(_lastSweep, now) < SweepInterval) return;
        _lastSweep = now;
        // A complete head may be waiting for queue capacity. It must survive any timeout.
        while (!TryMeasureMessage(_nextSn, out _, out _)) {
            var candidate = _outsideWindow;
            foreach (var (sn, fragment) in _pending) {
                if (candidate == null || unchecked(sn - _nextSn) <= unchecked(candidate.Value.Sn - _nextSn)) {
                    candidate = new RecoveryPoint(sn, fragment.Remaining, fragment.ReceivedAt);
                }
            }
            if (candidate is not { } first || _clock.GetElapsedTime(first.FirstSeen, now) < FragmentLifetime) {
                return;
            }

            // Even a middle fragment identifies the end of its message. Its payload cannot
            // be delivered on its own, but the following sequence starts a new message.
            var lastSkipped = unchecked(first.Sn + first.Remaining);
            Log.Warn($"KCP {_conv}: capture gap timed out, skipping SN {_nextSn} through {lastSkipped}.");
            foreach (var sn in _pending.Keys) {
                if (unchecked(sn - _nextSn) <= unchecked(lastSkipped - _nextSn)) {
                    _pending.Remove(sn);
                }
            }
            _nextSn = unchecked(lastSkipped + 1);
            QueueCompleteMessages();
        }
    }
}
