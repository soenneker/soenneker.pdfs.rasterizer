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
    private ReadOnlyMemory<byte> _first;
    private List<ReadOnlyMemory<byte>>? _more;
    private int _total;

    internal void Append(ReadOnlyMemory<byte> chunk)
    {
        if(chunk.IsEmpty) return;
        if(_first.IsEmpty) _first=chunk;
        else (_more??=[]).Add(chunk);
        _total=checked(_total+chunk.Length);
    }

    internal ReadOnlyMemory<byte> Data()
    {
        if(_more==null) return _first;
        var bytes=new byte[_total];
        _first.CopyTo(bytes);
        int offset=_first.Length;
        foreach(var chunk in _more) {chunk.CopyTo(bytes.AsMemory(offset));offset+=chunk.Length;}
        return bytes;
    }
}
