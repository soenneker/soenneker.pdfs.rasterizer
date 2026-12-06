using System;
using System.Collections.Generic;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxPacketBand
{
    private readonly JpxTagTree _included,_zero;
    private readonly int _columns, _style;
    internal JpxBlockData[] Blocks {get;}

    internal JpxPacketBand(int sx,int sy,int w,int h,int blockWidth,int blockHeight,int band,int plane,int style,int originX,int originY)
    {
        _style=style;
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

    internal void Header(JpxPacketReader reader,int layer,List<(JpxSegment Segment,int Length)> pending)
    {
        for(int i=0;i<Blocks.Length;i++)
        {
            var b=Blocks[i];int x=i%_columns,y=i/_columns;
            if(b.Passes==0)
            {
                if(_included.Read(reader,x,y,layer+1)>layer) continue;
                int zeros=_zero.Read(reader,x,y,b.Plane+1);
                if(zeros>b.Plane) throw new InvalidDataException("Invalid JPEG 2000 zero bit planes.");
                b.Plane-=zeros;
            }
            else if(reader.Bits(1)==0) continue;
            int pass=b.Passes;
            b.Passes+=reader.BlockPasses(ref b.LengthBase);
            if(b.Passes>3*b.Plane+1) throw new InvalidDataException("Too many coding passes in JPEG 2000 block.");
            while (pass<b.Passes)
            {
                int index=JpxBlockData.SegmentIndex(pass,_style);
                int end=pass+1;
                if ((_style&5)==0) end=b.Passes;
                else while (end<b.Passes && JpxBlockData.SegmentIndex(end,_style)==index) end++;
                pending.Add((b.Segment(index),reader.Length(b.LengthBase,end-pass)));
                pass=end;
            }
        }
    }
}
