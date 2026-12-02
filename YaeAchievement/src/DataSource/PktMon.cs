using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;
using PacketDotNet;
using YaeAchievement.Network;
using YaeAchievement.Utilities;

namespace YaeAchievement.DataSource;

internal static unsafe partial class PktMon {

    private const int MaxPacketSize = 9000;
    private static int _capturing;

    // Consumes packets on the capture task started by Utils.StartAndWaitResult.
    public static void StartCapture() {
        if (Interlocked.CompareExchange(ref _capturing, 1, 0) != 0) {
            throw new InvalidOperationException("PktMon capture is already running.");
        }
        using var capture = new CaptureSession();
        EventHandler onExit = (_, _) => capture.Dispose();
        AppDomain.CurrentDomain.ProcessExit += onExit;
        try {
            capture.Start();
            capture.ProcessPackets();
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
            throw new PlatformNotSupportedException(
                "The required Windows PktMon API is unavailable. Use --capture Pcap instead.", ex);
        } finally {
            capture.Dispose();
            AppDomain.CurrentDomain.ProcessExit -= onExit;
            Volatile.Write(ref _capturing, 0);
        }
    }

    private sealed record CapturedPacket(StreamMetadata Metadata, byte[] Data) {
        private static readonly long UnixEpochFileTime = DateTime.UnixEpoch.ToFileTimeUtc();
        private const long MaxPcapTicks = (uint.MaxValue + 1L) * TimeSpan.TicksPerSecond - 1;

        // Classic PCAP stores unsigned Unix seconds. Fall back at receipt so queue delays don't skew the time.
        public long UnixTimeTicks { get; } =
            Metadata.TimeStamp >= UnixEpochFileTime && Metadata.TimeStamp <= UnixEpochFileTime + MaxPcapTicks
                ? Metadata.TimeStamp - UnixEpochFileTime
                : Math.Clamp(DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks, 0, MaxPcapTicks);
    }

    private sealed partial class CaptureSession : IDisposable {

        private readonly Lock _lifecycleLock = new();
        private readonly Lock _fileLock = new();
        private readonly BlockingCollection<CapturedPacket> _packets = new(8192);
        private readonly Dictionary<uint, Session> _sessions = [];
        private readonly Dictionary<LinkLayers, BinaryWriter> _files = [];
        private readonly HashSet<(ulong Group, ushort Count)> _seen = [];
        private readonly Queue<(ulong Group, ushort Count)> _recent = [];
        private readonly string _fileSuffix = $"{DateTimeOffset.Now:yyyy-MM-dd-HH_mm_ss}_{Guid.NewGuid():N}";
        private GCHandle _context;
        private nint _handle, _session, _stream;
        private LegacyCapture? _legacy;
        private ExceptionDispatchInfo? _failure;
        private volatile bool _stopping;

        public void Start() {
            lock (_lifecycleLock) {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (!TryInitializeRealtime()) {
                    SentrySdk.AddBreadcrumb("Old", "PktMonApi");
                    _legacy = new LegacyCapture(this);
                    _legacy.Start();
                    return;
                }
                SentrySdk.AddBreadcrumb("New", "PktMonApi");
                CheckResult(PacketMonitorCreateLiveSession(_handle, $"YaeAchievement-{Environment.ProcessId}", out _session),
                    "PacketMonitorCreateLiveSession");
                AddNetworkInterfaces();
                foreach (ushort port in (ReadOnlySpan<ushort>) [22101, 22102]) {
                    AddPortConstraint(port, true);
                    AddPortConstraint(port, false);
                }

                _context = GCHandle.Alloc(this);
                var config = new StreamConfiguration {
                    UserContext = GCHandle.ToIntPtr(_context),
                    EventCallback = &OnStreamEvent,
                    DataCallback = &OnPacketData,
                    BufferSizeMultiplier = 10,
                    TruncationSize = MaxPacketSize,
                };
                CheckResult(PacketMonitorCreateRealtimeStream(_handle, &config, out _stream), "PacketMonitorCreateRealtimeStream");
                CheckResult(PacketMonitorAttachOutputToSession(_session, _stream), "PacketMonitorAttachOutputToSession");
                CheckResult(PacketMonitorSetSessionActive(_session, 1), "PacketMonitorSetSessionActive");
            }
        }

        private bool TryInitializeRealtime() {
            try {
                var result = PacketMonitorInitialize(0x00010000, 0, out var handle);
                // E_NOTIMPL or HRESULT_FROM_WIN32(NOT_SUPPORTED, CALL_NOT_IMPLEMENTED, REVISION_MISMATCH).
                if ((uint) result is 0x80004001 or 0x80070032 or 0x80070078 or 0x8007051A) return false;
                CheckResult(result, "PacketMonitorInitialize");
                _handle = handle;
                return true;
            } catch (EntryPointNotFoundException) {
                return false;
            }
        }

        private void AddNetworkInterfaces() {
            // The returned list contains pointers to native specifications; pass them back
            // unchanged rather than duplicating the data-source structure layouts here.
            nuint capacity = 0;
            while (true) {
                var buffer = capacity == 0 ? null : (byte*) NativeMemory.Alloc(capacity);
                try {
                    var result = PacketMonitorEnumDataSources(_handle, 1, 0, capacity, out var needed, buffer);
                    if ((result >= 0 || (uint) result is 0x8007007A or 0x800700EA) && needed > capacity) {
                        capacity = needed;
                        continue;
                    }
                    CheckResult(result, "PacketMonitorEnumDataSources");
                    if (capacity < (nuint) sizeof(DataSourceList)) {
                        throw new InvalidOperationException("PktMon did not return any network interfaces.");
                    }
                    var list = (DataSourceList*) buffer;
                    if (list->Count == 0) {
                        throw new InvalidOperationException("PktMon did not find any network interfaces.");
                    }
                    if (list->Count > (capacity - (nuint) sizeof(nint)) / (nuint) sizeof(nint)) {
                        throw new InvalidDataException("PktMon returned an invalid data-source list.");
                    }
                    var sources = &list->FirstSource;
                    for (uint i = 0; i < list->Count; i++) {
                        CheckResult(PacketMonitorAddSingleDataSourceToSession(_session, sources[i]),
                            "PacketMonitorAddSingleDataSourceToSession");
                    }
                    return;
                } finally {
                    NativeMemory.Free(buffer);
                }
            }
        }

        private void AddPortConstraint(ushort port, bool source) {
            var constraint = new ProtocolConstraint {
                IsPresent = (1u << 5) | (1u << (source ? 11 : 12)),
                TransportProtocol = 17, // IPPROTO_UDP
                Port1 = source ? port : (ushort) 0,
                Port2 = source ? (ushort) 0 : port,
            };
            var name = $"UDP-{port}-{(source ? "source" : "destination")}";
            name.AsSpan().CopyTo(new Span<char>(constraint.Name, MaxFilterNameLength));
            CheckResult(PacketMonitorAddCaptureConstraint(_session, &constraint), "PacketMonitorAddCaptureConstraint");
        }

        public void Enqueue(StreamDataDescriptor* descriptor) {
            if (_stopping || _failure != null) return;
            if (descriptor == null || descriptor->Data == null) {
                throw new InvalidDataException("PktMon returned an empty packet descriptor.");
            }
            if (descriptor->MissedPacketReadCount != 0 || descriptor->MissedPacketWriteCount != 0) {
                throw new IOException("PktMon lost packets in its real-time stream. Restart the capture.");
            }
            if (descriptor->MetadataOffset > descriptor->DataSize ||
                descriptor->DataSize - descriptor->MetadataOffset < sizeof(StreamMetadata) ||
                descriptor->PacketOffset > descriptor->DataSize ||
                descriptor->PacketLength > descriptor->DataSize - descriptor->PacketOffset ||
                descriptor->PacketLength > MaxPacketSize) {
                throw new InvalidDataException("PktMon returned invalid packet offsets or lengths.");
            }
            var metadata = Unsafe.ReadUnaligned<StreamMetadata>((byte*) descriptor->Data + descriptor->MetadataOffset);
            if (metadata.DropReason != 0 || descriptor->PacketLength == 0) return;
            QueuePacket(metadata, new ReadOnlySpan<byte>((byte*) descriptor->Data + descriptor->PacketOffset,
                (int) descriptor->PacketLength).ToArray());
        }

        private void QueuePacket(StreamMetadata metadata, byte[] data) {
            if (_stopping || _failure != null) return;
            if (!_packets.TryAdd(new CapturedPacket(metadata, data))) {
                throw new IOException("PktMon packet queue is full. Restart the capture.");
            }
        }

        public void Fail(Exception error) {
            if (_stopping) return;
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(error), null);
            _packets.CompleteAdding();
        }

        public void ProcessPackets() {
            foreach (var packet in _packets.GetConsumingEnumerable()) {
                if (_stopping || _failure != null) break;
                ProcessPacket(packet);
            }
            _failure?.Throw();
        }

        private void ProcessPacket(CapturedPacket packet) {
            LinkLayers? linkType = packet.Metadata.PacketType switch {
                1 => LinkLayers.Ethernet,
                2 => LinkLayers.Ieee80211,
                3 => LinkLayers.Raw,
                _ => null,
            };
            if (linkType is not { } link) return;

            UdpPacket? udp;
            try {
                if (link == LinkLayers.Ieee80211) {
                    // PacketDotNet does not traverse the LLC/SNAP payload of a Wi-Fi
                    // data frame. Decode its IP payload while retaining the original PCAP frame.
                    if (!TryGetWifiIpOffset(packet.Data, out var offset)) return;
                    udp = PacketDotNet.Packet.ParsePacket(LinkLayers.Raw, packet.Data.AsSpan(offset).ToArray()).Extract<UdpPacket>();
                } else {
                    udp = PacketDotNet.Packet.ParsePacket(link, packet.Data).Extract<UdpPacket>();
                }
                if (udp is not { PayloadData.Length: > 0 } || udp.Length != udp.PayloadData.Length + 8) return;
            } catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException) {
                Log.Debug("Ignoring an incomplete PktMon packet.", ex);
                return;
            }
            if (udp.SourcePort is not (22101 or 22102) && udp.DestinationPort is not (22101 or 22102)) return;

            // PktCount distinguishes packets within an NBL group, including segmented packets.
            var key = (packet.Metadata.PktGroupId, packet.Metadata.PktCount);
            if (!_seen.Add(key)) return;
            _recent.Enqueue(key);
            if (_recent.Count > 8192) _seen.Remove(_recent.Dequeue());

            WritePacket(link, packet);
            var data = udp.PayloadData.AsSpan();
            if (data.Length == 20) {
                var conv = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, sizeof(uint)));
                var token = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, sizeof(uint)));
                switch (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(16, sizeof(uint)))) {
                    case 0x14514545:
                        _sessions[conv] = new Session(conv, token);
                        Log.Debug($"Connection {conv:X4} established.");
                        break;
                    case 0x19419494:
                        if (_sessions.Remove(conv, out var session)) session.Terminate();
                        Log.Debug($"Connection {conv:X4} terminated.");
                        break;
                }
            } else if (data.Length > 32) {
                var conv = BinaryPrimitives.ReadUInt32LittleEndian(data);
                if (_sessions.TryGetValue(conv, out var session)) session.OnRawPacket(udp);
            }
        }

        private void WritePacket(LinkLayers linkType, CapturedPacket packet) {
            lock (_fileLock) {
                if (_stopping) return;
                if (!_files.TryGetValue(linkType, out var writer)) {
                    var path = Path.Combine(GlobalVars.DataPath, $"capture_pktmon_{(int) linkType}_{_fileSuffix}.pcap");
                    writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                    _files.Add(linkType, writer);
                    // Write PCAP directly so this backend does not require wpcap.dll.
                    writer.Write(0xA1B2C3D4u);
                    writer.Write((ushort) 2);
                    writer.Write((ushort) 4);
                    writer.Write(0);
                    writer.Write(0u);
                    writer.Write((uint) MaxPacketSize);
                    writer.Write((uint) linkType);
                    Native.MoveFileEx(path, null, MOVE_FILE_FLAGS.MOVEFILE_DELAY_UNTIL_REBOOT);
                }
                var timestamp = packet.UnixTimeTicks;
                writer.Write((uint) (timestamp / TimeSpan.TicksPerSecond));
                writer.Write((uint) (timestamp % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond));
                writer.Write((uint) packet.Data.Length);
                writer.Write((uint) packet.Data.Length);
                writer.Write(packet.Data);
                writer.Flush();
            }
        }

        public void Dispose() {
            lock (_lifecycleLock) {
                if (_stopping) return;
                _stopping = true;
                _legacy?.Dispose();
                if (_session != 0) PacketMonitorSetSessionActive(_session, 0);
                if (_stream != 0) PacketMonitorCloseRealtimeStream(_stream);
                if (_session != 0) PacketMonitorCloseSessionHandle(_session);
                if (_handle != 0) PacketMonitorUninitialize(_handle);
                if (_context.IsAllocated) _context.Free();
                _packets.CompleteAdding();
                lock (_fileLock) {
                    foreach (var writer in _files.Values) writer.Dispose();
                    _files.Clear();
                }
            }
        }
    }

    private static bool TryGetWifiIpOffset(ReadOnlySpan<byte> frame, out int offset) {
        offset = 0;
        if (frame.Length < 24) return false;
        var control = BinaryPrimitives.ReadUInt16LittleEndian(frame);
        if ((control & 0x000C) != 0x0008 || (control & 0x4000) != 0) return false; // Data, unencrypted.
        var headerSize = (control & 0x0300) == 0x0300 ? 30 : 24; // Four addresses for WDS.
        if ((control & 0x0080) != 0) { // QoS data.
            if (frame.Length < headerSize + 2 || (frame[headerSize] & 0x80) != 0) return false; // A-MSDU.
            headerSize += 2;
            if ((control & 0x8000) != 0) headerSize += 4; // HT control.
        }
        if (frame.Length < headerSize + 8) return false;
        var snap = frame.Slice(headerSize, 8);
        ReadOnlySpan<byte> snapPrefix = [0xAA, 0xAA, 0x03, 0x00, 0x00];
        if (!snap[..5].SequenceEqual(snapPrefix) || snap[5] is not (0 or 0xF8)) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(snap[6..]) is not (0x0800 or 0x86DD)) return false;
        offset = headerSize + 8;
        return true;
    }

    private static void CheckResult(int result, string operation) {
        if (result < 0) {
            var error = Marshal.GetExceptionForHR(result);
            throw new ExternalException($"{operation} failed (0x{result:X8}): {error?.Message}", result);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnPacketData(nint context, StreamDataDescriptor* descriptor) {
        var capture = (CaptureSession) GCHandle.FromIntPtr(context).Target!;
        try {
            capture.Enqueue(descriptor);
        } catch (Exception ex) {
            // Never unwind managed exceptions through PktMon's native callback thread.
            capture.Fail(ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnStreamEvent(nint context, StreamEventInfo* info, uint kind) {
        var capture = (CaptureSession) GCHandle.FromIntPtr(context).Target!;
        try {
            if (kind is 1 or 2) { // PacketMonitorStreamEventStopped or PacketMonitorStreamEventFatalError
                capture.Fail(info != null && info->Reason != 0
                    ? new Win32Exception((int) info->Reason)
                    : new EndOfStreamException("The PktMon real-time stream stopped unexpectedly."));
            }
        } catch (Exception ex) {
            capture.Fail(ex);
        }
    }

}
