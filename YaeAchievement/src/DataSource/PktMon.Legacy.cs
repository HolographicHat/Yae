using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.System.Diagnostics.Etw;
using YaeAchievement.Utilities;

namespace YaeAchievement.DataSource;

internal static unsafe partial class PktMon {

    private static readonly Guid LegacyProvider = new("4d4f80d9-c8bd-4d73-bb5b-19c90402c5ac");

    // The pre-streaming API controls one global capture. Never take over an active
    // capture or replace filters installed by another application.
    private sealed class LegacyCapture(CaptureSession owner) : IDisposable {

        private readonly string _name = $"YaeAchievement-PktMon-{Environment.ProcessId}-{Guid.NewGuid():N}";
        private readonly string _filterPrefix = $"Yae-{Guid.NewGuid():N}-";
        private ulong _trace;
        private PROCESSTRACE_HANDLE _reader = new(ulong.MaxValue);
        private EVENT_TRACE_PROPERTIES* _properties;
        private GCHandle _context;
        private Thread? _thread;
        private uint _filtersCreated;
        private bool _started;
        private volatile bool _stopping;

        public void Start() {
            LegacyStatus status = default;
            CheckLegacyResult(PktmonGetStatus(&status), "PktmonGetStatus");
            if (status.Active != 0) {
                throw new InvalidOperationException("The global PktMon capture is already in use.");
            }
            uint filterCount = 0;
            var result = PktmonGetFilterList(null, &filterCount);
            if (result != 122) CheckLegacyResult(result, "PktmonGetFilterList");
            if (filterCount != 0) {
                throw new InvalidOperationException("PktMon already has global filters. Remove them before starting this capture.");
            }

            var size = (uint) (sizeof(EVENT_TRACE_PROPERTIES) + (_name.Length + 1) * sizeof(char));
            _properties = (EVENT_TRACE_PROPERTIES*) NativeMemory.AllocZeroed(size);
            _properties->Wnode.BufferSize = size;
            _properties->Wnode.Guid = Guid.NewGuid();
            _properties->Wnode.ClientContext = 1; // QPC; ProcessTrace converts timestamps to FILETIME.
            _properties->Wnode.Flags = 0x00020000; // WNODE_FLAG_TRACED_GUID
            _properties->BufferSize = 64; // KB per ETW buffer
            _properties->MinimumBuffers = 8;
            _properties->MaximumBuffers = 64;
            _properties->LogFileMode = 0x00000100; // EVENT_TRACE_REAL_TIME_MODE
            _properties->FlushTimer = 1;
            _properties->LoggerNameOffset = (uint) sizeof(EVENT_TRACE_PROPERTIES);
            fixed (char* name = _name) {
                ulong trace;
                CheckLegacyResult((uint) Native.StartTrace(&trace, name, _properties), "StartTrace");
                _trace = trace;
            }

            foreach (ushort port in (ReadOnlySpan<ushort>) [22101, 22102]) {
                var filter = new LegacyFilter { Size = 200, TransportProtocol = 17, Port1 = port };
                // Legacy Port1 matches either endpoint, so one filter per port covers both directions.
                (_filterPrefix + port).AsSpan().CopyTo(new Span<char>(filter.Name, 64));
                CheckLegacyResult(PktmonAddFilter(&filter), "PktmonAddFilter");
                _filtersCreated++;
            }
            var provider = LegacyProvider;
            CheckLegacyResult((uint) Native.EnableTraceEx2(_trace, &provider, 1, 4, 0x10, 0, 0, null), "EnableTraceEx2");

            _context = GCHandle.Alloc(owner);
            fixed (char* name = _name) {
                var logfile = new EVENT_TRACE_LOGFILEW {
                    LoggerName = name,
                    Context = (void*) GCHandle.ToIntPtr(_context),
                    BufferCallback = &OnLegacyBuffer,
                    ProcessTraceMode = 0x00000100 | 0x10000000 // REAL_TIME | EVENT_RECORD
                };
                logfile.Anonymous2.EventRecordCallback = &OnLegacyEvent;
                _reader = Native.OpenTrace(&logfile);
                if (_reader.Value == ulong.MaxValue) {
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "OpenTrace failed.");
                }
            }
            _thread = new Thread(ProcessEvents) { IsBackground = true, Name = "PktMon ETW reader" };
            _thread.Start();

            // Legacy enums are one-based: capture all = 1, NIC selection = 2.
            // Selection 0 succeeds but monitors no components on this API version.
            var options = new LegacyStart { CaptureType = 1, ComponentSelection = 2, PacketSize = MaxPacketSize };
            CheckLegacyResult(PktmonStart(&options, null), "PktmonStart");
            _started = true;
            Log.Debug("Using the legacy PktMon API with a real-time ETW consumer.");
        }

        private void ProcessEvents() {
            try {
                var reader = _reader;
                var result = (uint) Native.ProcessTrace(&reader, 1, null, null);
                if (!_stopping) {
                    owner.Fail(new Win32Exception(result == 0 ? 1067 : (int) result, "PktMon ETW processing stopped unexpectedly."));
                }
            } catch (Exception ex) {
                if (!_stopping) owner.Fail(ex);
            }
        }

        public void Dispose() {
            if (_stopping) return;
            _stopping = true;
            if (_started) {
                var result = PktmonStop(null);
                if (result != 0) Log.Warn($"PktmonStop failed: 0x{result:X8}.");
            }
            if (_trace != 0) {
                var result = Native.ControlTrace(_trace, null, _properties, EVENT_TRACE_CONTROL.EVENT_TRACE_CONTROL_STOP);
                if (result != 0) Log.Warn($"Stopping the PktMon ETW session failed: {result}.");
            }
            if (_reader.Value != ulong.MaxValue) Native.CloseTrace(_reader);
            // CloseTrace can return before the final callback has completed. Keep the
            // GCHandle alive until ProcessTrace returns and the reader thread exits.
            _thread?.Join();
            if (_context.IsAllocated) _context.Free();
            NativeMemory.Free(_properties);
            if (_filtersCreated != 0) RemoveOwnedFilters();
        }

        private void RemoveOwnedFilters() {
            uint count = 0;
            var result = PktmonGetFilterList(null, &count);
            if ((result is not (0 or 122)) || count != _filtersCreated) {
                Log.Warn("PktMon global filters changed; leaving them untouched.");
                return;
            }
            var filters = stackalloc LegacyFilter[(int) count];
            if (PktmonGetFilterList(filters, &count) != 0) return;
            for (var i = 0; i < count; i++) {
                var name = new ReadOnlySpan<char>(filters[i].Name, 64);
                if (!name.StartsWith(_filterPrefix.AsSpan(), StringComparison.Ordinal)) {
                    Log.Warn("PktMon global filters changed; leaving them untouched.");
                    return;
                }
            }
            result = PktmonRemoveAllFilters();
            if (result != 0) Log.Warn($"PktmonRemoveAllFilters failed: 0x{result:X8}.");
        }
    }

    private sealed partial class CaptureSession {
        public void EnqueueLegacy(EVENT_RECORD* record) {
            if (_stopping || _failure != null || record->EventHeader.ProviderId != LegacyProvider ||
                record->EventHeader.EventDescriptor.Id != 160) return;
            if (record->EventHeader.EventDescriptor.Version != 0) {
                throw new InvalidDataException("Unsupported legacy PktMon packet event version.");
            }
            // ETW serializes manifest fields consecutively; this header is packed,
            // unlike the aligned StreamMetadata structure used by the modern API.
            var data = new ReadOnlySpan<byte>(record->UserData, record->UserDataLength);
            if (data.Length < 34) throw new InvalidDataException("Truncated PktMon ETW event header.");
            var originalSize = BinaryPrimitives.ReadUInt16LittleEndian(data[30..]);
            var loggedSize = BinaryPrimitives.ReadUInt16LittleEndian(data[32..]);
            if (loggedSize > data.Length - 34) throw new InvalidDataException("Truncated PktMon ETW packet data.");
            if (originalSize != loggedSize || loggedSize > MaxPacketSize) return;
            var metadata = new StreamMetadata {
                PktGroupId = BinaryPrimitives.ReadUInt64LittleEndian(data),
                PktCount = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]),
                AppearanceCount = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]),
                DirectionName = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]),
                PacketType = BinaryPrimitives.ReadUInt16LittleEndian(data[14..]),
                ComponentId = BinaryPrimitives.ReadUInt16LittleEndian(data[16..]),
                EdgeId = BinaryPrimitives.ReadUInt16LittleEndian(data[18..]),
                DropReason = BinaryPrimitives.ReadUInt32LittleEndian(data[22..]),
                DropLocation = BinaryPrimitives.ReadUInt32LittleEndian(data[26..]),
                TimeStamp = record->EventHeader.TimeStamp,
            };
            QueuePacket(metadata, data.Slice(34, loggedSize));
        }
    }

    private static void CheckLegacyResult(uint result, string operation) {
        // These exports return Win32 error codes, not HRESULTs.
        if (result != 0) throw new Win32Exception((int) result, $"{operation} failed (0x{result:X8}).");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnLegacyEvent(EVENT_RECORD* record) {
        var owner = (CaptureSession) GCHandle.FromIntPtr((nint) record->UserContext).Target!;
        try {
            owner.EnqueueLegacy(record);
        } catch (Exception ex) {
            owner.Fail(ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnLegacyBuffer(EVENT_TRACE_LOGFILEW* logfile) {
        var owner = (CaptureSession) GCHandle.FromIntPtr((nint) logfile->Context).Target!;
        try {
            if (logfile->EventsLost == 0) return 1;
            owner.Fail(new IOException("PktMon ETW buffers lost packets. Restart the capture."));
        } catch (Exception ex) {
            owner.Fail(ex);
        }
        return 0;
    }

    // Private ABI recovered from the system DLL; see docs/pktmon-legacy-api.md.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct LegacyStart {
        [FieldOffset(0)] public uint CaptureType;
        [FieldOffset(8)] public uint ComponentSelection;
        [FieldOffset(12)] public ushort ComponentCount;
        [FieldOffset(16)] public uint* ComponentIds;
        [FieldOffset(24)] public ushort PacketSize;
    }

    [StructLayout(LayoutKind.Explicit, Size = 200)]
    private struct LegacyFilter {
        [FieldOffset(0)] public ushort Size;
        [FieldOffset(2)] public fixed char Name[64];
        [FieldOffset(146)] public byte TransportProtocol;
        [FieldOffset(186)] public ushort Port1;
    }

    [StructLayout(LayoutKind.Explicit, Size = 4156)]
    private struct LegacyStatus {
        [FieldOffset(0)] public byte Active;
    }

    [LibraryImport("PktMonApi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PktmonGetStatus(LegacyStatus* status);

    [LibraryImport("PktMonApi.dll")]
    private static partial uint PktmonStart(LegacyStart* options, void* logConfig);

    [LibraryImport("PktMonApi.dll")]
    private static partial uint PktmonStop(LegacyStatus* status);

    [LibraryImport("PktMonApi.dll")]
    private static partial uint PktmonAddFilter(LegacyFilter* filter);

    [LibraryImport("PktMonApi.dll")]
    private static partial uint PktmonGetFilterList(LegacyFilter* filters, uint* count);

    [LibraryImport("PktMonApi.dll")]
    private static partial uint PktmonRemoveAllFilters();
}
