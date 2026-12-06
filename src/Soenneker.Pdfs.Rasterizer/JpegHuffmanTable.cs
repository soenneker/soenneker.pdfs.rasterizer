using System;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpegHuffmanTable
{
    private readonly int[] _first = new int[17], _limit = new int[17], _offset = new int[17];
    private readonly byte[] _symbols;

    internal JpegHuffmanTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
    {
        _symbols = symbols.ToArray();
        int code = 0, index = 0;
        for (int length = 1; length <= 16; length++)
        {
            _first[length] = code;
            _offset[length] = index;
            index += counts[length - 1];
            code += counts[length - 1];
            if (code >= 1 << length) throw new InvalidDataException("Oversubscribed JPEG Huffman table.");
            _limit[length] = code;
            code <<= 1;
        }
    }

    internal int Read(JpegBitReader bits)
    {
        int code = 0;
        for (int length = 1; length <= 16; length++)
        {
            code = code * 2 + bits.Bit();
            if (code < _limit[length]) return _symbols[_offset[length] + code - _first[length]];
        }
        throw new InvalidDataException("Unknown JPEG Huffman code.");
    }
}
