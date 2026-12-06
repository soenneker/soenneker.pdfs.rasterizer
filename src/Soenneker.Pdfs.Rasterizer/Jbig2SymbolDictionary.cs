using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class Jbig2SymbolDictionary
{
    internal static Jbig2Symbol[] Decode(ReadOnlyMemory<byte> segment, List<Jbig2Symbol> symbols, Queue<Jbig2HuffmanTable> tables, ref long pixels,
        long budget, out long retained, CancellationToken cancellation)
    {
        var data = segment.Span;
        int flags = BinaryPrimitives.ReadUInt16BigEndian(data);
        if ((flags & 1)!=0) return Huffman(segment,symbols,tables,ref pixels,budget,out retained,cancellation);
        if ((flags & ~0x0c00) != 0) throw new NotSupportedException("Unsupported JBIG2 symbol dictionary coding flags.");
        int template = flags >> 10, pos = 2;
        var adaptive = new (int,int)[template == 0 ? 4 : 1];
        for (int i = 0; i < adaptive.Length; i++)
        {
            int x = (sbyte)data[pos++], y = (sbyte)data[pos++];
            if (y > 0 || y == 0 && x >= 0) throw new InvalidDataException("Invalid JBIG2 dictionary template.");
            adaptive[i] = (x,y);
        }
        int exports = BinaryPrimitives.ReadInt32BigEndian(data[pos..]), count = BinaryPrimitives.ReadInt32BigEndian(data[(pos+4)..]);
        if ((uint)count > 65536 - symbols.Count || (uint)exports > symbols.Count + count)
            throw new InvalidDataException("Invalid JBIG2 symbol count.");
        int total = symbols.Count + count;
        long reserve = 32L * total + 8L * exports + 1536;
        var contexts = Jbig2GenericRegion.Contexts(template, budget - reserve);
        var decoder = new MqDecoder(segment[(pos+8)..]);
        var heights = new Jbig2Integer(decoder);
        var widths = new Jbig2Integer(decoder);
        var runs = new Jbig2Integer(decoder);
        int height = 0;
        while (symbols.Count < total)
        {
            cancellation.ThrowIfCancellationRequested();
            height = checked(height + heights.Required());
            int width = 0, start = symbols.Count;
            while (widths.Read() is int delta)
            {
                width = checked(width + delta);
                if (width is < 1 or > 250000 || height < 1 || symbols.Count >= total || (pixels -= (long)width * height) < 0)
                    throw new InvalidDataException("Invalid JBIG2 symbol dimensions.");
                var bits = Jbig2GenericRegion.Bitmap(decoder, contexts, template, adaptive, false, width, height, budget - reserve, cancellation);
                reserve += bits.Length;
                symbols.Add(new(width,height,bits));
            }
            if (symbols.Count == start) throw new InvalidDataException("Empty JBIG2 height class.");
        }
        return Export(symbols,exports,runs.Required,out retained);
    }

    private static Jbig2Symbol[] Huffman(ReadOnlyMemory<byte> segment,List<Jbig2Symbol> symbols,Queue<Jbig2HuffmanTable> tables,ref long pixels,
        long budget,out long retained,CancellationToken cancellation)
    {
        int flags=BinaryPrimitives.ReadUInt16BigEndian(segment.Span);
        if ((flags & ~0x7d)!=0 || ((flags>>2)&3)==2 || ((flags>>4)&3)==2) throw new NotSupportedException("Unsupported Huffman symbol dictionary flags.");
        int exports=BinaryPrimitives.ReadInt32BigEndian(segment.Span[2..]), count=BinaryPrimitives.ReadInt32BigEndian(segment.Span[6..]);
        if ((uint)count>65536-symbols.Count || (uint)exports>symbols.Count+count) throw new InvalidDataException("Invalid JBIG2 dictionary size.");
        var bits=new Jbig2BitReader(segment[10..]);
        var table=Jbig2StandardTables.All;
        var heights=((flags>>2)&3)==3?Jbig2HuffmanTable.Take(tables):table[(flags & 4)!=0?4:3];
        var widths=((flags>>4)&3)==3?Jbig2HuffmanTable.Take(tables):table[(flags & 16)!=0?2:1];
        var bitmapSize=(flags&64)!=0?Jbig2HuffmanTable.Take(tables):table[0];
        int total=symbols.Count+count,height=0;
        long reserve=64L*total+8L*exports;
        if (reserve>budget) throw new InvalidDataException("JBIG2 dictionary exceeds budget.");
        var sizes=new List<int>();
        while (symbols.Count<total)
        {
            cancellation.ThrowIfCancellationRequested();
            height=checked(height+heights.Required(bits));
            int width=0,combined=0;
            sizes.Clear();
            while (widths.Read(bits) is int delta)
            {
                width=checked(width+delta);
                combined=checked(combined+width);
                if (width<1 || height<1 || combined>250000 || sizes.Count>=total-symbols.Count ||
                    (pixels-=(long)width*height)<0) throw new InvalidDataException("Invalid collective bitmap dimensions.");
                sizes.Add(width);
            }
            if (sizes.Count==0) throw new InvalidDataException("Empty Huffman height class.");
            int bytes=bitmapSize.Required(bits),stride=(combined+7)/8;
            long size=(long)height*stride;
            if (size*2+reserve>budget) throw new InvalidDataException("JBIG2 collective bitmap exceeds budget.");
            ReadOnlyMemory<byte> bitmap=bytes==0?bits.Bytes(checked((int)size)):
                new FaxDecoder(bits.Bytes(bytes),cancellation).DecodeMmr(combined,height,budget-reserve);
            int start=0;
            foreach (int w in sizes)
            {
                int pitch=(w+7)/8;
                reserve+=checked(pitch*height);
                if (size+reserve>budget) throw new InvalidDataException("JBIG2 symbols exceed budget.");
                var glyph=new byte[pitch*height];
                for (int y=0;y<height;y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int x=0;x<w;x++)
                        if ((bitmap.Span[y*stride+((start+x)>>3)] & (128>>((start+x)&7)))!=0)
                            glyph[y*pitch+(x>>3)]|=(byte)(128>>(x&7));
                }
                symbols.Add(new(w,height,glyph));
                start+=w;
            }
        }
        return Export(symbols,exports,()=>table[0].Required(bits),out retained);
    }

    private static Jbig2Symbol[] Export(List<Jbig2Symbol> symbols,int exports,Func<int> nextRun,out long retained)
    {
        int total=symbols.Count;
        var result = new Jbig2Symbol[exports];
        int index = 0, written = 0;
        bool export = false;
        retained = 96L + 8L * exports;
        for (int step=0; index < total; step++)
        {
            int run = nextRun();
            if (step > 2L*total+1 || (uint)run > total-index || export && run > exports-written)
                throw new InvalidDataException("Invalid JBIG2 symbol export run.");
            if (export)
            {
                symbols.CopyTo(index,result,written,run);
                for (int j=0; j<run; j++) retained += 48L + symbols[index+j].Bits.Length;
                written += run;
            }
            index += run; export = !export;
        }
        if (written != exports) throw new InvalidDataException("Incomplete JBIG2 symbol exports.");
        return result;
    }
}
