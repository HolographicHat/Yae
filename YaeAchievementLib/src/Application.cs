using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Yae.Utilities;
using static Yae.GameMethod;

namespace Yae;

internal static unsafe class Application {

    private static bool _initialized;

    [UnmanagedCallersOnly(EntryPoint = "YaeMain")]
    private static uint Awake(nint hModule) {
        if (Interlocked.Exchange(ref _initialized, true)) {
            return 1;
        }
        Native.RegisterUnhandledExceptionHandler();
        Log.UseConsoleOutput();
        Log.Trace("~");
        Goshujin.Init();
        Goshujin.LoadTasks();
        Goshujin.LoadMethodTable();
        Goshujin.ResumeMainThread();
        //
        Native.WaitMainWindow();
        Log.ResetConsole();
        //
        if ((nint) ToInt32 != Native.ModuleBase) {
            MinHook.Attach(ToInt32, &OnToInt32, out _toInt32);
        }
        if ((nint) ToUInt16 != Native.ModuleBase) {
            MinHook.Attach(ToUInt16, &OnToUInt16, out _toUInt16);
        }
        MinHook.Attach(UpdateNormalProp, &OnUpdateNormalProp, out _updateNormalProp);
        if ((nint) EventSystemUpdate != Native.ModuleBase) {
            MinHook.Attach(EventSystemUpdate, &OnEventSystemUpdate, out _eventSystemUpdate);
        }
        return 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "YaeWndHook")]
    private static nint WndHook(int nCode, nint wParam, nint lParam) {
        ((delegate*unmanaged<nint, uint>) &Awake)(0);
        return User32.CallNextHookEx(0, nCode, wParam, lParam);
    }

    #region RecvPacket

    internal static readonly HashSet<uint> RequiredPackets = [];

    private static delegate*unmanaged<byte*, int, int> _toInt32;

    [UnmanagedCallersOnly] // ToInt32(Il2CppArray*, int)
    private static int OnToInt32(byte* val, int startIndex) {
        var ret = _toInt32(val, startIndex);
        var arr = new ReadOnlySpan<byte>(val + 0x20, *(int*) (val + 0x18));
        if (startIndex != 6 || arr.Length < 12 || arr.Read<ushort>(0) != 0x6745) {
            return ret;
        }
        OnPacketData(arr);
        return ret;
    }

    private static delegate*unmanaged<byte*, int, ushort> _toUInt16;

    [UnmanagedCallersOnly] // ToUInt16(Il2CppArray*, int)
    private static ushort OnToUInt16(byte* val, int startIndex) {
        var ret = _toUInt16(val, startIndex);
        var arr = new ReadOnlySpan<byte>(val + 0x20, *(int*) (val + 0x18));
        if (ret != 0xAB89 || arr.Length < 12 || arr.Read<ushort>(0) != 0x6745) {
            return ret;
        }
        OnPacketData(arr);
        return ret;
    }

    private static void OnPacketData(ReadOnlySpan<byte> arr) {
        var cmdId = BinaryPrimitives.ReverseEndianness(arr.Read<ushort>(2));
        if (RequiredPackets.Contains(cmdId) && TryGetData(arr, out var data, out var allocated)) {
            try {
                Goshujin.PushPacketData(cmdId, data);
            } finally {
                if (allocated) {
                    NativeMemory.Free((void*) data.AsPointer());
                }
            }
        }
        return;
        static bool TryGetData(ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> data, out bool allocated) {
            var headerLen = BinaryPrimitives.ReverseEndianness(raw.Read<ushort>(4));
            var rawDataLen = BinaryPrimitives.ReverseEndianness(raw.Read<int>(6));
            if (12 + headerLen + rawDataLen > raw.Length || raw.Read<ushort>(10 + headerLen + rawDataLen) != 0xAB89) {
                allocated = false;
                data = default;
                return false;
            }
            var header = raw.Slice(10, headerLen);
            var rawData = raw.Slice(10 + headerLen, rawDataLen);
            var unzipLen = GetDecompressedSize(header);
            if (unzipLen == 0) {
                allocated = false;
                data = rawData;
                return true;
            }
            var unzipBuf = NativeMemory.Alloc(unzipLen);
            fixed (void* rawDataPtr = rawData) {
                if (!Decompress(*TcpStatePtr, *SharedInfoPtr, rawDataPtr, rawData.Length, unzipBuf, unzipLen)) {
                    NativeMemory.Free(unzipBuf);
                    throw new InvalidDataException("Decompress failed.");
                }
            }
            allocated = true;
            data = new ReadOnlySpan<byte>(unzipBuf, (int) unzipLen);
            return true;
        }
    }

    private static uint GetDecompressedSize(ReadOnlySpan<byte> header) {
        var offset = 0;
        ulong tag;
        while (offset != header.Length && (tag = ReadRawVarInt64(header, ref offset)) != 0) {
            if (tag == 64) {
                return (uint) ReadRawVarInt64(header, ref offset);
            }
            switch (tag & 7) {
                case 0:
                    ReadRawVarInt64(header, ref offset);
                    break;
                case 1:
                    offset += 8;
                    break;
                case 2:
                    var len = (int) ReadRawVarInt64(header, ref offset);
                    offset += len;
                    break;
                case 3:
                case 4:
                    throw new NotSupportedException();
                case 5:
                    offset += 4;
                    break;
            }
        }
        return 0;
    }

    private static ulong ReadRawVarInt64(ReadOnlySpan<byte> span, ref int offset) {
        ulong result = 0;
        for (var i = 0; i < 10; i++) {
            if (offset >= span.Length) {
                break;
            }
            var b = span[offset++];
            if (i == 9 && b > 1) {
                break;
            }
            result |= (ulong) (b & 0x7F) << (i * 7);
            if (b < 0x80) {
                return result;
            }
        }
        throw new InvalidDataException("CodedInputStream encountered a malformed varint.");
    }

    #endregion

    #region Prop

    internal static readonly HashSet<int> RequiredPlayerProperties = [];

    private static delegate*unmanaged<nint, int, double, double, int, void> _updateNormalProp;

    [UnmanagedCallersOnly]
    private static void OnUpdateNormalProp(nint @this, int type, double value, double lastValue, int state) {
        _updateNormalProp(@this, type, value, lastValue, state);
        Goshujin.PushPlayerProp(type, value);
    }

    #endregion

    #region EnterGate

    private static long _lastTryEnterTime;
    
    private static delegate*unmanaged<nint, void> _eventSystemUpdate;

    [UnmanagedCallersOnly]
    public static void OnEventSystemUpdate(nint @this) {
        _eventSystemUpdate(@this);
        if (Environment.TickCount64 - _lastTryEnterTime > 200) {
            var obj = FindGameObject(NewString("BtnStart"u8.AsPointer()));
            if (obj != 0 && SimulatePointerClick(@this, obj)) {
                MinHook.Detach((nint) EventSystemUpdate);
            }
            _lastTryEnterTime = Environment.TickCount64;
        }
    }

    #endregion

}
