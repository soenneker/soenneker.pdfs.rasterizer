using System;
using System.Collections.Generic;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxPacketBand
{
    private readonly JpxTagTree _included,_zero;
    private readonly int _columns;
    internal JpxBlockData[] Blocks {get;}

    internal JpxPacketBand(int sx,int sy,int w,int h,int blockWidth,int blockHeight,int band,int plane,int originX,int originY)
    {
        int offsetX=sx%blockWidth,offsetY=sy%blockHeight;
        _columns=(w+offsetX+blockWidth-1)/blockWidth;
        int rows=(h+offsetY+blockHeight-1)/blockHeight;
        _included=new(_columns,rows);_zero=new(_columns,rows);
        Blocks=new JpxBlockData[checked(_columns*rows)];
        for(int i=0;i<Blocks.Length;i++)
        {
            int x=i%_columns*blockWidth-offsetX,y=i/_columns*blockHeight-offsetY;
            Blocks[i]=new(sx-originX+Math.Max(0,x),sy-originY+Math.Max(0,y),Math.Min(w,x+blockWidth)-Math.Max(0,x),Math.Min(h,y+blockHeight)-Math.Max(0,y),band,plane);
        }
    }

    internal void Header(JpxPacketReader reader,int layer,List<(JpxBlockData Block,int Length)> pending)
    {
        for(int i=0;i<Blocks.Length;i++)
        {
            var b=Blocks[i];int x=i%_columns,y=i/_columns;
            if(b.Passes==0)
            {
                if(_included.Read(reader,x,y,layer+1)>layer) continue;
                int zeros=_zero.Read(reader,x,y,32);
                if(zeros>=32) throw new InvalidDataException("Invalid JPEG 2000 zero bit planes.");
                b.Plane-=zeros;
            }
            else if(reader.Bits(1)==0) continue;
            var contribution=reader.Block(ref b.LengthBase);
            b.Passes+=contribution.Passes;
            if(b.Passes>3*b.Plane+1) throw new InvalidDataException("Too many coding passes in JPEG 2000 block.");
            pending.Add((b,contribution.Length));
        }
    }
}
