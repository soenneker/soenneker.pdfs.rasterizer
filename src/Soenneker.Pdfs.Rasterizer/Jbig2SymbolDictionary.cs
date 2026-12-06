using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class Jbig2SymbolDictionary
{
    internal static Jbig2Symbol[] Decode(ReadOnlyMemory<byte> segment, List<Jbig2Symbol> symbols, Queue<Jbig2HuffmanTable> tables, ref long pixels,
        long budget, Jbig2Contexts? previous, out Jbig2Contexts? saved, out long retained, CancellationToken cancellation)
    {
        var data = segment.Span;
        int flags = BinaryPrimitives.ReadUInt16BigEndian(data);
        if ((flags & 1)!=0) return Huffman(segment,symbols,tables,ref pixels,budget,previous,out saved,out retained,cancellation);
        if ((flags & ~0x1f02) != 0) throw new NotSupportedException("Unsupported JBIG2 symbol dictionary coding flags.");
        int template = (flags >> 10)&3, pos = 2;
        bool aggregate=(flags&2)!=0;
        var adaptive = new (int,int)[template == 0 ? 4 : 1];
        for (int i = 0; i < adaptive.Length; i++)
        {
            int x = (sbyte)data[pos++], y = (sbyte)data[pos++];
            if (y > 0 || y == 0 && x >= 0) throw new InvalidDataException("Invalid JBIG2 dictionary template.");
            adaptive[i] = (x,y);
        }
        int refTemplate=(flags>>12)&1;
        var offsets=aggregate && refTemplate==0 ? segment.Slice(pos,4) : default;
        pos+=offsets.Length;
        int exports = BinaryPrimitives.ReadInt32BigEndian(data[pos..]), count = BinaryPrimitives.ReadInt32BigEndian(data[(pos+4)..]);
        if ((uint)count > 65536 - symbols.Count || (uint)exports > symbols.Count + count)
            throw new InvalidDataException("Invalid JBIG2 symbol count.");
        int total = symbols.Count + count;
        long reserve = 32L * total + 8L * exports + 1536;
        var contextSet=new Jbig2Contexts(flags,data[2..pos],previous,budget-reserve);
        saved=(flags&512)!=0?contextSet:null;
        var contexts=contextSet.Generic;
        var decoder = new MqDecoder(segment[(pos+8)..]);
        var heights = new Jbig2Integer(decoder);
        var widths = new Jbig2Integer(decoder);
        var runs = new Jbig2Integer(decoder);
        var aggregationCount = new Jbig2Integer(decoder);
        Jbig2TextCodes? text=null;
        if (aggregate)
        {
            int idBits=total<2?0:BitOperations.Log2((uint)total-1)+1;
            reserve+=(1<<idBits)+8192+contexts.Length+(refTemplate==0?8192:1024);
            if (reserve>budget) throw new InvalidDataException("JBIG2 dictionary contexts exceed budget.");
            text=Jbig2TextCodes.Arithmetic(decoder,idBits);
            text.Configure(refTemplate,offsets.Span,contextSet.Refinement);
        }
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
                Jbig2Symbol symbol;
                int instances=text==null?0:aggregationCount.Required();
                if (text==null)
                    symbol=new(width,height,Jbig2GenericRegion.Bitmap(decoder,contexts,template,adaptive,false,width,height,budget-reserve,cancellation));
                else if (instances==1)
                {
                    int id=text.SymbolId();
                    if ((uint)id>=symbols.Count) throw new InvalidDataException("Missing refinement symbol.");
                    symbol=text.Refined(symbols[id],width,height,text.Dx(),text.Dy(),budget-reserve,cancellation);
                }
                else
                    symbol=new(width,height,Jbig2TextRegion.Compose(text,symbols,width,height,18,instances,budget-reserve,ref pixels,cancellation));
                reserve+=symbol.Bits.Length;
                symbols.Add(symbol);
            }
            if (symbols.Count == start) throw new InvalidDataException("Empty JBIG2 height class.");
        }
        return Export(symbols,exports,runs.Required,out retained);
    }

    private static Jbig2Symbol[] Huffman(ReadOnlyMemory<byte> segment,List<Jbig2Symbol> symbols,Queue<Jbig2HuffmanTable> tables,ref long pixels,
        long budget,Jbig2Contexts? previous,out Jbig2Contexts? saved,out long retained,CancellationToken cancellation)
    {
        int flags=BinaryPrimitives.ReadUInt16BigEndian(segment.Span);
        if ((flags & ~0x13ff)!=0 || ((flags>>2)&3)==2 || ((flags>>4)&3)==2) throw new NotSupportedException("Unsupported Huffman symbol dictionary flags.");
        bool aggregate=(flags&2)!=0;
        int refTemplate=(flags>>12)&1, pos=2;
        var offsets=aggregate && refTemplate==0?segment.Slice(pos,4):default;
        pos+=offsets.Length;
        int exports=BinaryPrimitives.ReadInt32BigEndian(segment.Span[pos..]), count=BinaryPrimitives.ReadInt32BigEndian(segment.Span[(pos+4)..]);
        if ((uint)count>65536-symbols.Count || (uint)exports>symbols.Count+count) throw new InvalidDataException("Invalid JBIG2 dictionary size.");
        var bits=new Jbig2BitReader(segment[(pos+8)..]);
        var table=Jbig2StandardTables.All;
        var heights=((flags>>2)&3)==3?Jbig2HuffmanTable.Take(tables):table[(flags & 4)!=0?4:3];
        var widths=((flags>>4)&3)==3?Jbig2HuffmanTable.Take(tables):table[(flags & 16)!=0?2:1];
        var bitmapSize=(flags&64)!=0?Jbig2HuffmanTable.Take(tables):table[0];
        int total=symbols.Count+count,height=0;
        long reserve=64L*total+8L*exports;
        if (reserve>budget) throw new InvalidDataException("JBIG2 dictionary exceeds budget.");
        var contextSet=new Jbig2Contexts(flags,segment.Span[2..pos],previous,budget-reserve);
        saved=(flags&512)!=0?contextSet:null;
        var instancesTable=(flags&128)!=0?Jbig2HuffmanTable.Take(tables):table[0];
        Jbig2TextCodes? text=null;
        if (aggregate)
        {
            int idBits=total<2?1:BitOperations.Log2((uint)total-1)+1;
            text=new() { DeltaT=()=>table[10].Required(bits), FirstS=()=>table[5].Required(bits), DeltaS=()=>table[7].Read(bits),
                Within=()=>0, SymbolId=()=>(int)bits.Read(idBits), Refine=()=>(int)bits.Read(1),
                Dw=()=>table[14].Required(bits), Dh=()=>table[14].Required(bits),
                Dx=()=>table[14].Required(bits), Dy=()=>table[14].Required(bits),
                BitmapDecoder=()=>new MqDecoder(bits.Bytes(table[0].Required(bits))) };
            text.Configure(refTemplate,offsets.Span,contextSet.Refinement);
            reserve+=text.States.Length;
        }
        var sizes=new List<int>();
        while (symbols.Count<total)
        {
            cancellation.ThrowIfCancellationRequested();
            height=checked(height+heights.Required(bits));
            int width=0,combined=0, firstSymbol=symbols.Count;
            sizes.Clear();
            while (widths.Read(bits) is int delta)
            {
                width=checked(width+delta);
                if (!aggregate) combined=checked(combined+width);
                if (width is <1 or >250000 || height<1 || combined>250000 || sizes.Count>=total-symbols.Count ||
                    (pixels-=(long)width*height)<0) throw new InvalidDataException("Invalid collective bitmap dimensions.");
                if (text==null) sizes.Add(width);
                else
                {
                    int instances=instancesTable.Required(bits);
                    Jbig2Symbol symbol;
                    if (instances==1)
                    {
                        int id=text.SymbolId();
                        if ((uint)id>=symbols.Count) throw new InvalidDataException("Missing Huffman refinement symbol.");
                        symbol=text.Refined(symbols[id],width,height,text.Dx(),text.Dy(),budget-reserve,cancellation);
                    }
                    else symbol=new(width,height,Jbig2TextRegion.Compose(text,symbols,width,height,18,instances,budget-reserve,ref pixels,cancellation));
                    reserve+=symbol.Bits.Length;
                    symbols.Add(symbol);
                }
            }
            if (aggregate && symbols.Count>firstSymbol) continue;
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
