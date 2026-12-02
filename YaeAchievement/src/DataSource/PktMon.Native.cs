using System.Runtime.InteropServices;

namespace YaeAchievement.DataSource;

internal static unsafe partial class PktMon {

    // PACKETMONITOR_MAX_NAME_LENGTH in the version 1.0 PktMon ABI.
    private const int MaxFilterNameLength = 64;

    // ABI definitions from Microsoft's Packet Monitor reference:
    // https://learn.microsoft.com/windows/win32/pktmon/pktmon-reference
    [StructLayout(LayoutKind.Sequential)]
    private struct DataSourceList {
        public uint Count;
        public void* FirstSource;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamConfiguration {
        public nint UserContext;
        public delegate* unmanaged[Stdcall]<nint, StreamEventInfo*, uint, void> EventCallback;
        public delegate* unmanaged[Stdcall]<nint, StreamDataDescriptor*, void> DataCallback;
        public ushort BufferSizeMultiplier, TruncationSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamDataDescriptor {
        public void* Data;
        public uint DataSize, MetadataOffset, PacketOffset, PacketLength;
        public uint MissedPacketWriteCount, MissedPacketReadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamMetadata {
        public ulong PktGroupId;
        public ushort PktCount, AppearanceCount, DirectionName, PacketType, ComponentId, EdgeId, Reserved;
        public uint DropReason, DropLocation;
        public ushort Processor;
        public long TimeStamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamEventInfo {
        public byte IsFatalError;
        public uint Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProtocolConstraint {
        public fixed char Name[MaxFilterNameLength];
        public uint IsPresent;
        public fixed byte Mac1[6], Mac2[6];
        public ushort VlanId, EtherType, Dscp;
        public byte TransportProtocol;
        public fixed ulong Ip1[2], Ip2[2];
        public byte PrefixLength1, PrefixLength2;
        public ushort Port1, Port2;
        public byte TcpFlags;
        public uint EncapType;
        public ushort VxLanPort;
        public ulong Packets, Bytes;
    }

    [LibraryImport("PktMonApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int PacketMonitorInitialize(uint version, nint reserved, out nint handle);

    [LibraryImport("PktMonApi.dll")]
    private static partial void PacketMonitorUninitialize(nint handle);

    [LibraryImport("PktMonApi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int PacketMonitorCreateLiveSession(nint handle, string name, out nint session);

    [LibraryImport("PktMonApi.dll")]
    private static partial void PacketMonitorCloseSessionHandle(nint session);

    [LibraryImport("PktMonApi.dll")]
    private static partial int PacketMonitorEnumDataSources(nint handle, uint kind, byte showHidden,
        nuint capacity, out nuint needed, void* list);

    [LibraryImport("PktMonApi.dll")]
    private static partial int PacketMonitorAddSingleDataSourceToSession(nint session, void* source);

    [LibraryImport("PktMonApi.dll")]
    private static partial int PacketMonitorAddCaptureConstraint(nint session, ProtocolConstraint* constraint);

    [LibraryImport("PktMonApi.dll")]
    private static partial int PacketMonitorCreateRealtimeStream(nint handle, StreamConfiguration* config, out nint stream);

    [LibraryImport("PktMonApi.dll")]
    private static partial int PacketMonitorAttachOutputToSession(nint session, nint stream);

    [LibraryImport("PktMonApi.dll")]
    private static partial int PacketMonitorSetSessionActive(nint session, byte active);

    [LibraryImport("PktMonApi.dll")]
    private static partial void PacketMonitorCloseRealtimeStream(nint stream);
}
