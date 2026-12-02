// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable InconsistentNaming

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Google.Protobuf;
using Proto;
using YaeAchievement.Utilities;

namespace YaeAchievement.Network;

internal static unsafe partial class Oodle {

    private static readonly byte[] TcpStateCompressed = [
        0x78, 0xDA, 0xED, 0xD2, 0x3B, 0x0A, 0x84, 0x30, 0x18, 0x85, 0xD1, 0x1B, 0x5F, 0x03, 0x56, 0x59,
        0xC2, 0xEC, 0x7F, 0x85, 0x32, 0x8D, 0x06, 0x6C, 0xC6, 0x4E, 0xB0, 0x10, 0xF1, 0xF0, 0x11, 0x38,
        0xDC, 0xE2, 0xAF, 0xB2, 0x7C, 0x96, 0xBF, 0x7E, 0x53, 0x4A, 0xD7, 0x0F, 0xE3, 0x74, 0x58, 0xED,
        0x76, 0xBB, 0xDD, 0x6E, 0xB7, 0xDB, 0xED, 0x76, 0xBB, 0xDD, 0x6E, 0xB7, 0xDB, 0xED, 0x76, 0xBB,
        0xDD, 0x6E, 0xB7, 0x3F, 0x6B, 0x2F, 0xD1, 0x9B, 0xAB, 0xC9, 0xA5, 0xD7, 0x4E, 0x64, 0xFE, 0xAE,
        0xC9, 0xB0, 0xFF, 0x2C, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66,
        0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66,
        0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66,
        0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66,
        0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66,
        0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66, 0x66,
        0x66, 0x66, 0xE6, 0xBB, 0x5C, 0xA2, 0x37, 0x57, 0x93, 0x4B, 0xAF, 0x9D, 0x68, 0x7F, 0x49, 0x92,
        0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24,
        0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0x92, 0x24, 0x49,
        0x92, 0x24, 0x49, 0x92, 0x24, 0x49, 0xD2, 0xD9, 0x36, 0x8E, 0xDD, 0x95, 0x68,
    ];

    #if PUBLISH_AOT
    private const string LibName = "oodle-network-static";
    #else
    private const string LibName = "oodle-network-shared";
    #endif

    [LibraryImport(LibName)]
    private static partial nint OodleNetwork1_Shared_Size(int htbits);

    [LibraryImport(LibName)]
    [return:MarshalAs(UnmanagedType.I4)]
    private static partial bool OodleNetwork1TCP_Decode(nint state, nint shared, void* comp, nint compLen, void* raw, nint rawLen);

    private static readonly nint TcpStatePtr;

    private static readonly nint SharedInfoPtr;

    static Oodle() {
        const int dictLen = 0x400;
        var dict = Marshal.AllocHGlobal(dictLen);
        var sip = (nint*) Marshal.AllocHGlobal(OodleNetwork1_Shared_Size(10));
        sip[0] = dict;
        sip[1] = dict + dictLen;
        sip[2] = 0x03FF;
        sip[3] = 0x0004;
        sip[4] = 0x0005;
        SharedInfoPtr = (nint) sip;
        //
        const int tcpStateLength = 84104;
        TcpStatePtr = Marshal.AllocHGlobal(tcpStateLength);
        var tcpStateSpan = new Span<byte>((void*) TcpStatePtr, tcpStateLength);
        if (!ZLibDecoder.TryDecompress(TcpStateCompressed, tcpStateSpan, out var actLen) || actLen != tcpStateLength) {
            throw new InvalidDataException("Failed to decompress TcpState");
        }
    }

    public static bool Decompress(byte[] input, byte[] output) {
        fixed (byte* inputPtr = input) {
            fixed (byte* outputPtr = output) {
                return OodleNetwork1TCP_Decode(TcpStatePtr, SharedInfoPtr, inputPtr, input.Length, outputPtr, output.Length);
            }
        }
    }

}

internal enum PacketStatus {
    PACKET_CORRECT = 1,
    PACKET_NOT_COMPLETE = 2,
    PACKET_NOT_CORRECT = 3,
    PACKET_BUFF_IS_NULL = 4,
    PACKET_BUFF_LEN_SHORT = 5,
    PACKET_HEAD_MAGIC_ERROR = 6,
    PACKET_TAIL_MAGIC_ERROR = 7,
    PACKET_INVALID_CMD_ID = 8,
    PACKET_BODY_DECOMPRESS_ERROR = 9,
    PACKET_HEAD_PARSE_ERROR = 10,
}

[DebuggerDisplay("Length = {Length}")]
internal sealed class Packet {

    private bool _decrypted;

    private readonly byte[] _data;

    private PacketHead? _head;

    private byte[]? _body;

    public Packet(byte[] data) {
        if (data.Length < 12) {
            // ReSharper disable once LocalizableElement
            throw new ArgumentException("Packet data is too short.", nameof(data));
        }
        _data = data;
        _decrypted = BinaryPrimitives.ReadUInt16BigEndian(data) == 0x4567;
    }

    public int Length => _data.Length;

    public bool IsOversea { get; private set; }

    public ushort CmdId {
        get {
            InitData();
            return BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan().Slice(2, sizeof(ushort)));
        }
    }

    public bool TryGetContent([NotNullWhen(true)] out PacketHead? header, [NotNullWhen(true)] out byte[]? body, out PacketStatus status) {
        if (_head != null && _body != null) {
            status = PacketStatus.PACKET_CORRECT;
            header = _head;
            body = _body;
            return true;
        }
        header = null;
        body = null;
        InitData();
        if (!_decrypted) {
            status = PacketStatus.PACKET_NOT_CORRECT;
            return false;
        }
        var s = _data.AsSpan();
        var mHead = BinaryPrimitives.ReadUInt16BigEndian(s);
        if (mHead != 0x4567) {
            status = PacketStatus.PACKET_HEAD_MAGIC_ERROR;
            return false;
        }
        var headLength = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(4, sizeof(ushort)));
        var bodyLength = BinaryPrimitives.ReadUInt32BigEndian(s.Slice(6, sizeof(uint)));
        if (headLength > s.Length - 12 || bodyLength != s.Length - 12 - headLength) {
            status = PacketStatus.PACKET_NOT_COMPLETE;
            return false;
        }
        var mTail = BinaryPrimitives.ReadUInt16BigEndian(s.Slice((int) (10 + headLength + bodyLength), sizeof(ushort)));
        if (mTail != 0x89AB) {
            status = PacketStatus.PACKET_TAIL_MAGIC_ERROR;
            return false;
        }
        try {
            _head = PacketHead.Parser.ParseFrom(s.Slice(10, headLength));
        } catch (InvalidProtocolBufferException) {
            status = PacketStatus.PACKET_HEAD_PARSE_ERROR;
            return false;
        }
        var rawBody = s.Slice(10 + headLength, (int)bodyLength).ToArray();
        if (_head.DecompressSize != 0) {
            var expanded = new byte[_head.DecompressSize];
            if (!Oodle.Decompress(rawBody, expanded)) {
                status = PacketStatus.PACKET_BODY_DECOMPRESS_ERROR;
                return false;
            }
            rawBody = expanded;
        }
        _body = rawBody;
        status = PacketStatus.PACKET_CORRECT;
        header = _head;
        body = _body;
        return true;
    }

    private static readonly List<(SessionKey, bool)> _keys = [];

    public static void AddDispatchKey(ulong seed, bool isOversea) {
        _keys.Add((SessionKey.FromEc2bSeed(seed), isOversea));
    }

    public static void AddSessionKey(SessionKey key, bool isOversea) {
        _keys.Add((key, isOversea));
    }

    private void InitData() {
        if (_decrypted) return;
        foreach (var (key, isOversea) in _keys) {
            if (key.TryDecryptData(_data)) {
                IsOversea = isOversea;
                _decrypted = true;
                break;
            }
        }
    }

    public string ToBase64() => Convert.ToBase64String(_data);

    public Span<byte> Span() => _data.AsSpan();

}

internal sealed class SessionKey {

    private readonly byte[] _key;
    
    private SessionKey(byte[] key) {
        _key = key;
    }

    public bool TryDecryptData(Span<byte> data) {
        if ((MemoryMarshal.Read<ushort>(data) ^ MemoryMarshal.Read<ushort>(_key)) != 0x6745) {
            return false;
        }
        for (var i = 0; i < data.Length; i++) {
            data[i] ^= _key[i % _key.Length];
        }
        return true;
    }

    public static SessionKey FromEc2bSeed(ulong seed) {
        var key = new byte[4096];
        var rng = new MT19937(seed);
        var ulk = MemoryMarshal.Cast<byte, ulong>(key);
        for (var i = 0; i < 512; i ++) {
            ulk[i] = rng.NextUInt64();
        }
        return new SessionKey(key);
    }

    public static SessionKey Bruteforce(int time, ulong serverRand, ulong tHead) {
        for (var i = 0; i < 3000; i++) {
            var off = i % 2 == 0 ? i / 2 : -(i - 1) / 2;
            var cRng = new Random(time + off);
            for (var j = 0; j < 20; j++) {
                var clientRand = (ulong) (cRng.NextDouble() * ulong.MaxValue);
                var seed = clientRand ^ serverRand;
                var mRng1 = new MT19937(seed);
                var mRng2 = new MT19937(mRng1.NextUInt64());
                _ = mRng2.NextUInt64();
                var mRand = mRng2.NextUInt64();
                if (((tHead ^ mRand) & 0xFFFF_0000_FF00_FF00) == 0x4567000000000000) {
                    Log.Trace($"Session key found: i={i} j={j} seed={seed:X16} key[0]={mRand:X16}");
                    var key = new byte[4096];
                    var ulk = MemoryMarshal.Cast<byte, ulong>(key);
                    ulk[0] = BinaryPrimitives.ReverseEndianness(mRand);
                    for (var k = 1; k < 512; k ++) {
                        ulk[k] = BinaryPrimitives.ReverseEndianness(mRng2.NextUInt64());
                    }
                    return new SessionKey(key);
                }
            }
        }
        throw new InvalidOperationException("Failed to bruteforce session key, please report this issue to the developer.");
    }

}
