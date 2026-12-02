using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using PacketDotNet;
using YaeAchievement.Parsers;
using YaeAchievement.Utilities;

namespace YaeAchievement.Network;

public class Session(uint conv, uint token) {

    private readonly KcpPacketHandler _serverboundHandler = new(conv, token);
    private readonly KcpPacketHandler _clientboundHandler = new(conv, token);

    private int _sentTime;
    private bool _keyExchanged;
    private Packet? _playerTokenRsp;

    public void OnRawPacket(UdpPacket pkt) {
        var kcp = pkt.SourcePort is 22101 or 22102 ? _clientboundHandler : _serverboundHandler;
        kcp.Receive(pkt);
        PacketStatus lastStatus;
        while (_serverboundHandler.TryDequeue(out var packet)) {
            // OnPlayerLoginReq
            if (_keyExchanged && _playerTokenRsp != null && packet.Length > 256) {
                var rand = ReadServerRandFromTokenRsp(_playerTokenRsp);
                var star = BinaryPrimitives.ReadUInt64BigEndian(packet.Span());
                Log.Trace($"server rand: {rand:X16}, star: {star:X16}");
                var key = SessionKey.Bruteforce(_sentTime, rand, star);
                Packet.AddSessionKey(key, _playerTokenRsp.IsOversea);
                _playerTokenRsp = null;
            }
            Log.Trace($"C → S {packet.CmdId} {packet.Length}");
            if (packet.TryGetContent(out var head, out _, out lastStatus)) {
                // OnGetPlayerTokenReq
                if (!_keyExchanged && packet.Length > 344) {
                    _sentTime = (int) head.SentMs;
                }
            } else {
                Log.Error($"Serverbound packet decode fail: {lastStatus} {packet.ToBase64()}");
            }
        }
        while (_clientboundHandler.TryDequeue(out var packet)) {
            Log.Trace($"S → C {packet.CmdId} {packet.Length}");
            if (packet.TryGetContent(out _, out var bytes, out lastStatus)) {
                // GetPlayerTokenRsp
                if (!_keyExchanged && packet.Length > 688) {
                    _playerTokenRsp = packet;
                    _keyExchanged = true;
                }
                if (packet.CmdId == GlobalVars.AchievementInfo.NativeConfig.AchievementCmdId) {
                    AchievementAllDataNotify.OnReceive(bytes);
                    Utils.IsUnexpectedExit = false;
                }
            } else {
                var s = packet.ToBase64();
                Log.Error($"Clientbound packet decode fail: {lastStatus} {s[..Math.Min(s.Length, 120)]}");
            }
        }
        return;
        static ulong ReadServerRandFromTokenRsp(Packet pkt) {
            if (!pkt.TryGetContent(out _, out var body, out var state)) {
                throw new InvalidOperationException($"Failed to read GetPlayerTokenRsp packet: {state}");
            }
            uint tag;
            var stream = new CodedInputStream(body);
            while ((tag = stream.ReadTag()) != 0) {
                if ((tag & 7) == 2) { // Length-delimited
                    var ldBytes = stream.ReadRawBytes(stream.ReadLength());
                    if (ldBytes.Length != 344) {
                        continue;
                    }
                    var bytes = new byte[256];
                    if (!Convert.TryFromBase64String(Encoding.UTF8.GetString(ldBytes), bytes.AsSpan(), out _)) {
                        continue;
                    }
                    try {
                        using var rsa = RSA.Create();
                        rsa.FromXmlString(pkt.IsOversea ? GlobalVars.PrivateKey5 : GlobalVars.PrivateKey4);
                        var numBytes = rsa.Decrypt(bytes, RSAEncryptionPadding.Pkcs1);
                        return BinaryPrimitives.ReadUInt64BigEndian(numBytes);
                    } catch (CryptographicException) {
                        continue;
                    } catch (Exception e) {
                        Log.ErrorAndExit("Failed to decrypt server rand: {0}", e);
                        continue;
                    }
                }
                stream.SkipLastField();
            }
            throw new InvalidOperationException("No match field found in GetPlayerTokenRsp packet.");
        }
    }

    public void Terminate() {
        _clientboundHandler.Reset(0, 0);
        _serverboundHandler.Reset(0, 0);
    }

}
