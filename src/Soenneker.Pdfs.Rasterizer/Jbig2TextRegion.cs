using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class Jbig2TextRegion
{
    internal static byte[] Decode(ReadOnlyMemory<byte> segment, List<Jbig2Symbol> symbols, Queue<Jbig2HuffmanTable> customTables, int width, int height,
        long budget, ref long work, CancellationToken cancellation)
    {
        int flags = BinaryPrimitives.ReadUInt16BigEndian(segment.Span[17..]);
        bool huffman=(flags&1)!=0;
        if ((flags & 0x8002) != 0) throw new NotSupportedException("Unsupported JBIG2 text coding flags.");
        int instances = BinaryPrimitives.ReadInt32BigEndian(segment.Span[(huffman?21:19)..]);
        if ((uint)instances > 1000000 || instances != 0 && symbols.Count == 0) throw new InvalidDataException("Invalid JBIG2 instance count.");
        int strip = 1 << ((flags >> 2) & 3), corner = (flags >> 4) & 3, op = (flags >> 7) & 3;
        int ds = (short)(flags << 1) >> 11;
        bool transposed = (flags & 64) != 0, right = (corner & 2) != 0, bottom = (corner & 1) == 0;
        int idBits = symbols.Count < 2 ? 0 : BitOperations.Log2((uint)symbols.Count - 1) + 1;
        int stride = (width + 7) / 8, size = checked(stride * height);
        if ((long)size + (1<<idBits) + 2048 + 8L*symbols.Count > budget) throw new InvalidDataException("JBIG2 text exceeds budget.");
        var result = new byte[size];
        if ((flags & 512) != 0) Array.Fill(result,byte.MaxValue);
        Func<int> deltaT, first, withinStrip, symbolId;
        Func<int?> deltaS;
        if (huffman)
        {
            int selectors=BinaryPrimitives.ReadUInt16BigEndian(segment.Span[19..]);
            int fs=selectors&3, dsTable=(selectors>>2)&3, dt=(selectors>>4)&3;
            if (fs==2) throw new InvalidDataException("Invalid JBIG2 strip table.");
            var reader=new Jbig2BitReader(segment[25..]);
            var labels=SymbolCodes(reader,symbols.Count);
            var tables=Jbig2StandardTables.All;
            var firstTable=fs==3?Jbig2HuffmanTable.Take(customTables):tables[5+fs];
            var nextTable=dsTable==3?Jbig2HuffmanTable.Take(customTables):tables[7+dsTable];
            var stripTable=dt==3?Jbig2HuffmanTable.Take(customTables):tables[10+dt];
            deltaT=()=>stripTable.Required(reader);
            first=()=>firstTable.Required(reader);
            deltaS=()=>nextTable.Read(reader);
            withinStrip=()=>(int)reader.Read((flags>>2)&3);
            symbolId=()=>labels.Required(reader);
        }
        else
        {
            var decoder=new MqDecoder(segment[23..]);
            deltaT=new Jbig2Integer(decoder).Required;
            first=new Jbig2Integer(decoder).Required;
            deltaS=new Jbig2Integer(decoder).Read;
            withinStrip=new Jbig2Integer(decoder).Required;
            var ids=new byte[1<<idBits];
            symbolId=()=>
            {
                int id=1;
                for (int i=0;i<idBits;i++) id=2*id+decoder.Bit(ref ids[id]);
                return id-ids.Length;
            };
        }
        int stripT = checked(-deltaT()*strip), firstS=0, decoded=0;
        while (decoded < instances)
        {
            stripT = checked(stripT + deltaT()*strip);
            int s = firstS = checked(firstS + first());
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int t = strip==1 ? 0 : withinStrip();
                if ((uint)t >= strip || ++decoded>instances) throw new InvalidDataException("Invalid JBIG2 strip.");
                t = checked(stripT+t);
                int id=symbolId();
                if ((uint)id >= symbols.Count) throw new InvalidDataException("Invalid JBIG2 symbol identifier.");
                var glyph=symbols[id];
                int advance=(transposed ? glyph.Height : glyph.Width)-1;
                bool before=transposed ? bottom : right;
                if (before) s=checked(s+advance);
                int x=checked((transposed?t:s)-(right?glyph.Width-1:0));
                int y=checked((transposed?s:t)-(bottom?glyph.Height-1:0));
                if ((work-=(long)glyph.Width*glyph.Height)<0) throw new InvalidDataException("JBIG2 instance work limit exceeded.");
                for (int j=0; j<glyph.Height; j++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if ((uint)(y+j)>=height) continue;
                    for (int k=0; k<glyph.Width; k++)
                    {
                        if ((uint)(x+k)>=width) continue;
                        int addr=(y+j)*stride+((x+k)>>3), mask=128>>((x+k)&7);
                        bool a=(result[addr]&mask)!=0, b=(glyph.Bits[j*((glyph.Width+7)/8)+(k>>3)]&(128>>(k&7)))!=0;
                        bool bit=op switch {0=>a|b,1=>a&b,2=>a^b,_=>a==b};
                        result[addr]=(byte)(bit?result[addr]|mask:result[addr]&~mask);
                    }
                }
                if (!before) s=checked(s+advance);
                if (deltaS() is not int delta) break;
                s=checked(s+delta+ds);
            }
        }
        return result;
    }

    private static Jbig2HuffmanTable SymbolCodes(Jbig2BitReader reader,int count)
    {
        var lengths=new (int,int,int)[35];
        for (int i=0;i<lengths.Length;i++) lengths[i]=((int)reader.Read(4),0,i);
        var runs=new Jbig2HuffmanTable(lengths);
        var codes=new (int Width,int Suffix,int Base)[count];
        for (int i=0;i<count;)
        {
            int code=runs.Required(reader);
            int repeat=code switch {32=>3+(int)reader.Read(2),33=>3+(int)reader.Read(3),34=>11+(int)reader.Read(7),_=>1};
            if (repeat>count-i) throw new InvalidDataException("Oversized JBIG2 code length run.");
            int length=code<32?code:code==32 && i!=0?codes[i-1].Width:0;
            for (int j=0;j<repeat;j++,i++) codes[i]=(length,0,i);
        }
        reader.Align();
        return new(codes);
    }
}
