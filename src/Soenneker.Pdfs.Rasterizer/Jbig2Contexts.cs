using System;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Jbig2Contexts
{
    private readonly int _format;
    private readonly byte[] _offsets;
    internal byte[] Generic { get; }
    internal byte[] Refinement { get; }

    internal Jbig2Contexts(int flags,ReadOnlySpan<byte> offsets,Jbig2Contexts? previous,long budget)
    {
        _format=flags&0x1c03;
        _offsets=offsets.ToArray();
        int template=(flags>>10)&3;
        int generic=(flags&1)!=0?0:template switch {0=>65536,1=>8192,_=>1024};
        int refinement=(flags&2)==0?0:(flags&4096)==0?8192:1024;
        if ((long)generic+refinement>budget) throw new InvalidDataException("JBIG2 contexts exceed budget.");
        if ((flags&256)!=0)
        {
            if (previous==null || previous._format!=_format || !offsets.SequenceEqual(previous._offsets))
                throw new InvalidDataException("Missing or incompatible retained JBIG2 contexts.");
            Generic=(byte[])previous.Generic.Clone();
            Refinement=(byte[])previous.Refinement.Clone();
        }
        else { Generic=new byte[generic]; Refinement=new byte[refinement]; }
    }
}
