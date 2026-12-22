using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal ref struct PdfByteBuffer(Span<byte> initial)
{
    private Span<byte> _buffer = initial;
    private byte[]? _rented;
    private int _length;

    internal readonly ReadOnlySpan<byte> Written => _buffer[.._length];

    internal void WriteByte(byte value)
    {
        if (_length == _buffer.Length) Grow();
        _buffer[_length++] = value;
    }

    internal bool TryWriteHexBlock(ReadOnlySpan<byte> digits)
    {
        if (_buffer.Length - _length < digits.Length / 2) Grow();
        if (Convert.FromHexString(digits, _buffer[_length..], out _, out int written) != OperationStatus.Done)
            return false;

        _length += written;
        return true;
    }

    internal void WriteAscii85Group(ulong value, int count, long limit)
    {
        if (_length + count > Math.Min(limit, 64 * 1024 * 1024)) throw new InvalidDataException("ASCII85 stream exceeds limit.");
        if (value > uint.MaxValue) throw new InvalidDataException("Invalid ASCII85 group.");
        if (_buffer.Length - _length < 4) Grow();
        BinaryPrimitives.WriteUInt32BigEndian(_buffer[_length..], (uint)value);
        _length += count;
    }

    private void Grow()
    {
        byte[] next = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
        Written.CopyTo(next);
        if (_rented != null) ArrayPool<byte>.Shared.Return(_rented, clearArray: true);
        _buffer = _rented = next;
    }

    public void Dispose()
    {
        if (_rented != null) ArrayPool<byte>.Shared.Return(_rented, clearArray: true);
    }
}
