using System;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpegBitReader(ReadOnlyMemory<byte> data, int start)
{
    internal int Position { get; private set; } = start;
    private int _value;
    private int _bits;

    internal int Bit()
    {
        if (_bits == 0)
        {
            if (Position >= data.Length) throw new InvalidDataException("Truncated JPEG scan.");
            _value = data.Span[Position++];
            if (_value == 255 && (Position >= data.Length || data.Span[Position++] != 0))
                throw new InvalidDataException("Unexpected JPEG marker inside a block.");
            _bits = 8;
        }
        return (_value >> --_bits) & 1;
    }

    internal int Bits(int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++) value = value * 2 + Bit();
        return value;
    }

    internal int Signed(int count)
    {
        if (count == 0) return 0;
        int value = Bits(count);
        return value >= 1 << (count - 1) ? value : value + 1 - (1 << count);
    }

    internal void Restart(int number)
    {
        _bits = 0;
        if (Position >= data.Length || data.Span[Position++] != 255) throw new InvalidDataException("Missing JPEG restart marker.");
        while (Position < data.Length && data.Span[Position] == 255) Position++;
        if (Position >= data.Length || data.Span[Position++] != 0xd0 + number) throw new InvalidDataException("Incorrect JPEG restart marker.");
    }
}
