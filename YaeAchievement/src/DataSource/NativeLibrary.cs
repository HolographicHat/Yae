using System.IO.Pipes;
using Google.Protobuf;
using Proto;
using YaeAchievement.Parsers;
using YaeAchievement.Utilities;

namespace YaeAchievement.DataSource;

internal static class NativeLibrary {

    public static void StartCapture(GameProcess proc, MethodRvaConfig methodRva) {
        try {
            using var stream = new NamedPipeServerStream(GlobalVars.PipeName);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true);
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
            stream.WaitForConnection();
            var nativeConf = GlobalVars.AchievementInfo.NativeConfig;
            int type;
            while ((type = stream.ReadByte()) != -1) {
                Log.Trace($"Recv command {type:X2}");
                switch (type) {
                    case 0x03:
                        writer.Write(PlayerPropNotify.OnReceive(reader));
                        break;
                    case 0x04:
                        var cmdId = reader.ReadUInt16();
                        if (cmdId == nativeConf.AchievementCmdId) {
                            writer.Write(AchievementAllDataNotify.OnReceive(reader.ReadBytes()));
                            break;
                        }
#if STORE_DATA
                        if (cmdId == nativeConf.StoreCmdId) {
                            writer.Write(PlayerStoreNotify.OnReceive(reader.ReadBytes()));
                            break;
                        }
#endif
                        writer.Write(true);
                        break;
                    case 0xFA:
                        writer.Write(nativeConf.AchievementCmdId);
#if STORE_DATA
                        writer.Write(nativeConf.StoreCmdId);
#endif
                        writer.Write(uint.MaxValue); // EOF
                        break;
                    case 0xFB:
                        foreach (var propType in PlayerPropNotify.Props.Keys) {
                            writer.Write((int) propType);
                        }
                        writer.Write(uint.MaxValue); // EOF
                        break;
                    case 0xFD:
                        writer.Write(methodRva.DoCmd);
                        writer.Write(methodRva.UpdateNormalProp);
#if AUTO_ENTER_GATE
                        writer.Write(methodRva.NewString);
                        writer.Write(methodRva.FindGameObject);
                        writer.Write(methodRva.EventSystemUpdate);
                        writer.Write(methodRva.SimulatePointerClick);
#else
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0);
#endif
                        writer.Write(methodRva.ToInt32);
                        writer.Write(methodRva.TcpStatePtr);
                        writer.Write(methodRva.SharedInfoPtr);
                        writer.Write(methodRva.Decompress);
                        break;
                    case 0xFE:
                        proc.ResumeMainThread();
                        break;
                    case 0xFF:
                        writer.Write(true);
                        Utils.IsUnexpectedExit = false;
                        return;
                }
            }
        } catch (IOException e) when (e.Message == "Pipe is broken.") { } // SR.IO_PipeBroken
    }

}