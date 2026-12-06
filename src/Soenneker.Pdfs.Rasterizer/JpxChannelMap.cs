using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxChannelMap
{
    private ReadOnlyMemory<byte> _palette, _mapping, _definitions;
    private static int U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
    internal void Box(int kind,ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty) throw new InvalidDataException("Empty JP2 channel box.");
        switch (kind)
        {
            case 0x70636c72 when _palette.IsEmpty: _palette=body;break;
            case 0x636d6170 when _mapping.IsEmpty: _mapping=body;break;
            case 0x63646566 when _definitions.IsEmpty: _definitions=body;break;
            default: throw new InvalidDataException("Duplicate JP2 channel box.");
        }
    }

    internal byte[] Apply(byte[] source,int pixels,int[] precision,int inputBits,int colors,int maskMode,long budget,
        out int outputPrecision,out bool mixed,out byte[]? alpha,CancellationToken cancellation)
    {
        int channels=_mapping.IsEmpty?precision.Length:_mapping.Length/4;
        if (_mapping.Length%4!=0 || channels<colors || channels>colors+1 || colors is <1 or >4)
            throw new InvalidDataException("Invalid JP2 channel count.");
        int columns=0,entries=0;
        int[] depths=[],palette=[];
        if (!_palette.IsEmpty)
        {
            var data=_palette.Span;
            if (data.Length<3) throw new InvalidDataException("Truncated JP2 palette.");
            entries=U16(data);columns=data[2];
            if (data.Length<3+columns || entries==0 || columns==0 || _mapping.IsEmpty || (long)entries*columns*4>budget)
                throw new InvalidDataException("Invalid JP2 palette dimensions.");
            depths=new int[columns];
            int pos=3+columns;
            for (int c=0;c<columns;c++)
            {
                depths[c]=(data[3+c]&127)+1;
                if (depths[c]>38) throw new InvalidDataException("JP2 palette precision exceeds 38 bits.");
            }
            int stride=0;
            foreach (int depth in depths) stride+=(depth+7)/8;
            if (data.Length!=pos+entries*stride) throw new InvalidDataException("Invalid JP2 palette length.");
            palette=new int[entries*columns];
            for (int row=0;row<entries;row++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int c=0;c<columns;c++)
                {
                    int depth = depths[c];
                    long value = 0;
                    for (int b = 0; b < (depth + 7) / 8; b++) value = (value << 8) | data[pos++];
                    long paletteMaximum = (1L << depth) - 1;
                    value &= paletteMaximum;
                    if ((data[3+c] & 128) != 0) value ^= 1L << (depth-1);
                    palette[row*columns+c] = depth <= 16 ? (int)value : (int)((value * 65535 + paletteMaximum/2) / paletteMaximum);
                }
            }
            for (int c = 0; c < columns; c++) depths[c] = Math.Min(depths[c], 16);
            if (pos!=data.Length) throw new InvalidDataException("Invalid JP2 palette length.");
        }
        var components=new int[channels];
        var column=new int[channels];
        var bits=new int[channels];
        for (int c=0;c<channels;c++)
        {
            int component=c,which=-1;
            if (!_mapping.IsEmpty)
            {
                var entry=_mapping.Span[(4*c)..];
                component=U16(entry);
                if (entry[2]==1 && entry[3]<columns) which=entry[3];
                else if (entry[2]!=0 || entry[3]!=0) throw new InvalidDataException("Invalid JP2 palette channel.");
            }
            if ((uint)component>=precision.Length) throw new InvalidDataException("Invalid JP2 source component.");
            components[c]=component;column[c]=which;bits[c]=which<0?precision[component]:depths[which];
        }
        var order=new int[colors];
        Array.Fill(order,-1);
        int opacity=-1;
        if (!_definitions.IsEmpty)
        {
            var def=_definitions.Span;
            if (def.Length<2 || def.Length!=2+6*U16(def)) throw new InvalidDataException("Invalid JP2 channel definitions.");
            var taken=new bool[channels];
            for (int i=2;i<def.Length;i+=6)
            {
                int ch=U16(def[i..]),kind=U16(def[(i+2)..]),association=U16(def[(i+4)..]);
                if ((uint)ch>=channels || taken[ch]) throw new InvalidDataException("Invalid JP2 channel definition.");
                taken[ch]=true;
                if (kind==0 && association>=1 && association<=colors && order[association-1]==-1) order[association-1]=ch;
                else if (kind is 1 or 2 && association==0 && opacity==-1) opacity=ch;
                else if (kind!=65535) throw new NotSupportedException("Unsupported JP2 channel association.");
            }
        }
        if (opacity<0 && channels==colors+1) opacity=channels-1;
        for (int i=0;i<colors;i++)
        {
            if (order[i]>=0) continue;
            for (int c=0;c<channels;c++)
                if (c!=opacity && Array.IndexOf(order,c)<0) {order[i]=c;break;}
            if (order[i]<0) throw new InvalidDataException("Missing JP2 color component.");
        }
        if (maskMode!=0 && opacity<0) throw new InvalidDataException("Missing JP2 opacity channel.");
        outputPrecision=bits[order[0]]; mixed=false;
        for (int i=1;i<colors;i++) {mixed|=bits[order[i]]!=bits[order[0]];outputPrecision=Math.Max(outputPrecision,bits[order[i]]);}
        int sampleBits=outputPrecision is 1 or 2 or 4?outputPrecision:outputPrecision<=8?8:16;
        int maximum=(1<<sampleBits)-1,inputMax=(1<<inputBits)-1;
        long outputSize=(long)pixels*colors*(sampleBits<=8?1:2);
        if (source.Length+outputSize+(long)palette.Length*4+(maskMode==0?0:pixels)>budget) throw new InvalidDataException("JP2 channels exceed budget.");
        var result=new byte[checked((int)outputSize)];
        alpha=maskMode==0?null:new byte[pixels];
        int Value(int p,int ch,int max)
        {
            int component=components[ch],pos=p*precision.Length+component;
            int value=inputBits<=8?source[pos]:U16(source.AsSpan(2*pos));
            int cap=(1<<precision[component])-1;
            value=(int)(((long)value*cap+inputMax/2)/inputMax);
            if (column[ch]>=0)
            {
                value=palette[Math.Min(entries-1,value)*columns+column[ch]];
                cap=(1<<bits[ch])-1;
            }
            return (int)(((long)value*max+cap/2)/cap);
        }
        for (int p=0;p<pixels;p++)
        {
            if ((p&4095)==0) cancellation.ThrowIfCancellationRequested();
            int coverage=opacity>=0 && maskMode!=0?Value(p,opacity,65535):65535;
            if (alpha!=null) alpha[p]=(byte)((coverage+128)/257);
            for (int c=0;c<colors;c++)
            {
                int value=Value(p,order[c],maximum);
                if (maskMode==2) value=coverage==0?0:(int)Math.Min(maximum,((long)value*65535+coverage/2)/coverage);
                int index=p*colors+c;
                if (sampleBits<=8) result[index]=(byte)value;
                else BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2*index),(ushort)value);
            }
        }
        return result;
    }
}
