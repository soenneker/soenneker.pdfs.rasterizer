using System;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Jbig2HuffmanTable
{
    private readonly (int Width,int Suffix,int Base)[] _rows;
    private readonly ulong[] _first;
    private readonly int[] _offsets;

    internal Jbig2HuffmanTable((int Width,int Suffix,int Base)[] rows)
    {
        _rows=rows.Where(r=>r.Width>0).OrderBy(r=>r.Width).ToArray();
        int max=_rows.Length==0?0:_rows[^1].Width;
        if (max>32) throw new InvalidDataException("Invalid JBIG2 Huffman code length.");
        _first=new ulong[max+1];
        _offsets=new int[max+2];
        ulong first=0;
        int offset=0;
        for (int w=1;w<=max;w++)
        {
            _offsets[w]=offset;
            _first[w]=first;
            while (offset<_rows.Length && _rows[offset].Width==w) offset++;
            first+=(uint)(offset-_offsets[w]);
            if (first>(1UL<<w)) throw new InvalidDataException("Oversubscribed JBIG2 Huffman table.");
            first<<=1;
        }
        _offsets[max+1]=offset;
    }

    internal int? Read(Jbig2BitReader bits)
    {
        ulong code=0;
        for (int w=1;w<_first.Length;w++)
        {
            code=code*2+bits.Read(1);
            ulong index=code-_first[w];
            if (index >= (uint)(_offsets[w+1]-_offsets[w])) continue;
            var row=_rows[_offsets[w]+(int)index];
            if (row.Suffix==-1) return null;
            long suffix=bits.Read(Math.Abs(row.Suffix));
            return checked((int)(row.Base+(row.Suffix<0?-suffix:suffix)));
        }
        throw new InvalidDataException("Invalid JBIG2 Huffman code.");
    }

    internal int Required(Jbig2BitReader bits) => Read(bits) ?? throw new InvalidDataException("Unexpected JBIG2 Huffman out-of-band value.");
}
