using System;
using System.Collections.Generic;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxBlockData(int x,int y,int width,int height,int band,int plane)
{
    internal int X => x;
    internal int Y => y;
    internal int W => width;
    internal int H => height;
    internal int Band => band;
    internal int Plane {get;set;}=plane;
    internal int Passes {get;set;}
    internal int LengthBase=3;
    private JpxSegment? _first;
    private List<JpxSegment>? _additional;

    internal JpxSegment Segment(int index)
    {
        if (index==0) return _first ??= new JpxSegment();
        _additional ??= [];
        if (index==_additional.Count+1) _additional.Add(new());
        return _additional[index-1];
    }

    internal static int SegmentIndex(int pass,int style)
    {
        if ((style&4)!=0) return pass;
        if ((style&1)==0 || pass<10) return 0;
        int relative=pass-10;
        return 1+2*(relative/3)+(relative%3==2?1:0);
    }
}
