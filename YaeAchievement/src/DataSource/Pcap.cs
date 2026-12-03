using System.Buffers.Binary;
using System.Net.NetworkInformation;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;
using YaeAchievement.Network;
using YaeAchievement.Utilities;

namespace YaeAchievement.DataSource;

internal static class Pcap {

    private static readonly Dictionary<uint, Session> Sessions = [];

    private static readonly Dictionary<string, CaptureFileWriterDevice> CaptureFiles = [];

    public static void StartCapture() {
        foreach (var (i, device) in GetCaptureDevices().Index()) {
            var filePath = $"{GlobalVars.DataPath}/capture_{i}_{DateTimeOffset.Now:yyyy-MM-dd-HH_mm_ss}.pcap";
            var capdev = new CaptureFileWriterDevice(filePath, FileMode.CreateNew);
            capdev.Open();
            CaptureFiles[device.Name] = capdev;
            Native.MoveFileEx(filePath, null, MOVE_FILE_FLAGS.MOVEFILE_DELAY_UNTIL_REBOOT);
            //
            device.Open();
            device.OnPacketArrival += OnPacketArrival;
            device.StartCapture();
        }
    }

    private static IEnumerable<ICaptureDevice> GetCaptureDevices() {
        var deviceIds = NetworkInterface
            .GetAllNetworkInterfaces()
            .Where(f => f.OperationalStatus == OperationalStatus.Up &&
                        f.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(f => $"\\Device\\NPF_{f.Id}")
            .ToHashSet();
        foreach (var device in LibPcapLiveDeviceList.Instance) {
            if (deviceIds.Contains(device.Name)) {
                yield return device;
            }
        }
    }
    
    private static void OnPacketArrival(object sender, PacketCapture capture) {
        var rawCapture = capture.GetPacket();
        var rawPacket = rawCapture.GetPacket().Extract<UdpPacket>();
        if (rawPacket is not { HasPayloadData: true }) {
            return;
        }
        if (rawPacket.SourcePort is not (22101 or 22102) && rawPacket.DestinationPort is not (22101 or 22102)) {
            return;
        }
        CaptureFiles[capture.Device.Name].Write(rawCapture);
        var data = rawPacket.PayloadData.AsSpan();
        if (data.Length == 20) {
            var conv = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, sizeof(uint)));
            var toke = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, sizeof(uint)));
            var tail = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, sizeof(uint)));
            switch (tail) {
                case 0x14514545:
                    Sessions.Add(conv, new Session(conv, toke));
                    Log.Debug($"Connection {conv:X4} established.");
                    break;
                case 0x19419494: 
                    if (Sessions.Remove(conv, out var session)) {
                        session.Terminate();
                    }
                    Log.Debug($"Connection {conv:X4} terminated.");
                    break;
            }
        } else if (rawPacket.PayloadData.Length > 32) {
            var conv = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (Sessions.TryGetValue(conv, out var session)) {
                session.OnRawPacket(rawPacket);
            }
        }
    }

}
