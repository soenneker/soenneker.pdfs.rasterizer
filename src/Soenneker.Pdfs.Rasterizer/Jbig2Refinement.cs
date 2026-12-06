using System;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class Jbig2Refinement
{
    internal static byte[] Decode(ReadOnlyMemory<byte> segment, int width, int height, byte[] reference,
        int referenceStride, int originX, int originY, long budget, CancellationToken cancellation)
    {
        int flags = segment.Span[17], template = flags & 1, pos = 18;
        if (flags > 3) throw new InvalidDataException("Invalid JBIG2 refinement flags.");
        int ax = -1, ay = -1, bx = -1, by = -1;
        if (template == 0)
        {
            ax = (sbyte)segment.Span[pos++]; ay = (sbyte)segment.Span[pos++];
            bx = (sbyte)segment.Span[pos++]; by = (sbyte)segment.Span[pos++];
            if (ay > 0 || ay == 0 && ax >= 0) throw new InvalidDataException("Non-causal JBIG2 refinement template.");
        }
        return Bitmap(new MqDecoder(segment[pos..]),new byte[template==0?8192:1024],template,(flags&2)!=0,
            (ax,ay,bx,by),width,height,reference,referenceStride,originX,originY,width,height,0,0,budget,cancellation);
    }

    internal static byte[] Bitmap(MqDecoder mq,byte[] states,int template,bool prediction,
        (int ax,int ay,int bx,int by) adaptive,int width,int height,byte[] reference,int referenceStride,
        int originX,int originY,int referenceWidth,int referenceHeight,int dx,int dy,long budget,CancellationToken cancellation)
    {
        int stride=(width+7)/8,length=checked(stride*height);
        if ((long)length+states.Length>budget || (long)width*height>16000000)
            throw new InvalidDataException("JBIG2 refinement exceeds budget.");
        var (ax,ay,bx,by)=adaptive;
        var image=new byte[length];
        int Output(int x, int y) => (uint)x >= width || (uint)y >= height ? 0 : (image[y*stride+x/8] >> (7-(x&7))) & 1;
        int Reference(int x, int y)
        {
            long col=(long)x-dx,row=(long)y-dy;
            if ((ulong)col >= (uint)referenceWidth || (ulong)row >= (uint)referenceHeight) return 0;
            int sx=(int)col+originX,sy=(int)row+originY;
            return (reference[sy*referenceStride+sx/8]>>(7-(sx&7)))&1;
        }
        bool typical = false;
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (prediction && mq.Bit(ref states[template == 0 ? 16 : 8]) != 0) typical = !typical;
            // Shift the three reference rows together. Each pixel introduces one new column.
            int referenceBits = Reference(-1,y-1)<<7 | Reference(-1,y)<<4 | Reference(-1,y+1)<<1 |
                Reference(0,y-1)<<6 | Reference(0,y)<<3 | Reference(0,y+1);
            for (int x = 0; x < width; x++)
            {
                referenceBits = (referenceBits << 1 & 0b110_110_110) | Reference(x+1,y-1) << 6 |
                    Reference(x+1,y) << 3 | Reference(x+1,y+1);
                int bit;
                if (typical && referenceBits is 0 or 511) bit = referenceBits & 1;
                else
                {
                    int previous = Output(x+ax,y+ay) << 3 | Output(x,y-1) << 2 | Output(x+1,y-1) << 1 | Output(x-1,y);
                    int context = template == 0
                        ? previous << 9 | Reference(x+bx,y+by) << 8 | (referenceBits & 255)
                        : previous << 6 | ((referenceBits >> 7) & 1) << 5 | ((referenceBits >> 3) & 7) << 2 | (referenceBits & 3);
                    bit = mq.Bit(ref states[context]);
                }
                if (bit != 0) image[y*stride+x/8] |= (byte)(128 >> (x&7));
            }
        }
        return image;
    }
}
