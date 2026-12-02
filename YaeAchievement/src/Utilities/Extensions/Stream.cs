using System.ComponentModel;
using System.Runtime.CompilerServices;
using YaeAchievement.Utilities;

// ReSharper disable CheckNamespace

namespace Google.Protobuf;

[EditorBrowsable(EditorBrowsableState.Never)]
internal static class BinaryReaderExtensions {

    public static byte[] ReadBytes(this BinaryReader reader) {
        try {
            var length = reader.ReadInt32();
            if (length is < 0 or > 1 * 1024 * 1024) { // 1MB
                throw new ArgumentException(nameof(length));
            }
            var result = new byte[length];
            reader.BaseStream.ReadExactly(result);
            return result;
        } catch (Exception e) when (e is IOException or ArgumentException) {
            Log.ErrorAndExit(App.StreamReadDataFail);
            throw new UnreachableException();
        }
    }

    public static unsafe T UnsafeRead<T>(this BinaryReader reader) where T : unmanaged {
        Unsafe.SkipInit(out T value);
        var buf = new Span<byte>(&value, sizeof(T));
        reader.ReadExactly(buf);
        return value;
    }

}

[EditorBrowsable(EditorBrowsableState.Never)]
internal static class CodedInputStreamExtensions {

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReadRawBytes")]
    private static extern byte[] ReadRawBytesImpl(CodedInputStream stream, int size);

    public static byte[] ReadRawBytes(this CodedInputStream stream, int size) {
        return ReadRawBytesImpl(stream, size);
    }

    public static CodedInputStream ReadLengthDelimitedAsStream(this CodedInputStream stream) {
        return new CodedInputStream(ReadRawBytesImpl(stream, stream.ReadLength()));
    }

}
