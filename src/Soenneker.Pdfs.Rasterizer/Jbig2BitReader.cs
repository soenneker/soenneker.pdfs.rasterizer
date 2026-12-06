using System;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Jbig2BitReader(ReadOnlyMemory<byte> data)
{
    private int _position, _bit;

    internal uint Read(int count)
    {
        uint value=0;
        while (count>0)
        {
            if (_position >= data.Length) throw new InvalidDataException("Truncated JBIG2 Huffman data.");
            int take=Math.Min(count,8-_bit);
            value=(value<<take) | (uint)((data.Span[_position]>>(8-_bit-take)) & ((1<<take)-1));
            _bit+=take; count-=take;
            if (_bit==8) { _position++; _bit=0; }
        }
        return value;
    }

    internal void Align() { if (_bit!=0) { _position++; _bit=0; } }

    internal ReadOnlyMemory<byte> Bytes(int count)
    {
        Align();
        var slice=data.Slice(_position,count);
        _position+=count;
        return slice;
    }
}
