using System;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxPacketReader(ReadOnlyMemory<byte> data)
{
    internal bool NextMarker(int marker) => data.Length - Position >= 2 &&
        (data.Span[Position] << 8 | data.Span[Position + 1]) == marker;

    internal int Position { get; private set; }
    private int _bits, _current;
    internal int Bits(int count)
    {
        int value = 0;
        while (count-- > 0)
        {
            if (_bits == 0)
            {
                _bits = _current == 255 ? 7 : 8;
                _current = data.Span[Position++];
            }
            value = (value << 1) | ((_current >> --_bits) & 1);
        }
        return value;
    }
    internal void Align()
    {
        if (_current == 255) Position++;
        _bits = 0; _current = 0;
    }
    internal ReadOnlyMemory<byte> Take(int count)
    {
        var bytes = data.Slice(Position, count); Position += count; return bytes;
    }
    internal int BlockPasses(ref int lengthBase)
    {
        int passes = 1;
        if (Bits(1) != 0)
        {
            passes = 2;
            if (Bits(1) != 0)
            {
                passes = 3 + Bits(2);
                if (passes == 6) { passes += Bits(5); if (passes == 37) passes += Bits(7); }
            }
        }
        while (Bits(1) != 0) if (++lengthBase > 28) throw new InvalidDataException("JPEG 2000 packet length overflow.");
        return passes;
    }

    internal int Length(int lengthBase,int passes)
    {
        int passBits = BitOperations.Log2((uint)passes);
        if (lengthBase + passBits > 28) throw new InvalidDataException("JPEG 2000 packet length overflow.");
        return Bits(lengthBase + passBits);
    }
}
