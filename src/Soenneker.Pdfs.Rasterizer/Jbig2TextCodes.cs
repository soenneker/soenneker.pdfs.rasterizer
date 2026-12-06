using System;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Jbig2TextCodes
{
    internal required Func<int> DeltaT, FirstS, Within, SymbolId;
    internal required Func<int?> DeltaS;
    internal Func<int> Refine = () => 0;
    internal Func<int> Dw = null!, Dh = null!, Dx = null!, Dy = null!;
    internal Func<MqDecoder> BitmapDecoder = null!;
    internal byte[] States = [];
    internal int Template;
    internal (int,int,int,int) Adaptive = (-1,-1,-1,-1);

    internal static Jbig2TextCodes Arithmetic(MqDecoder mq,int bits)
    {
        var ids=new byte[1<<bits];
        return new()
        {
            DeltaT=new Jbig2Integer(mq).Required,FirstS=new Jbig2Integer(mq).Required,
            DeltaS=new Jbig2Integer(mq).Read,Within=new Jbig2Integer(mq).Required,
            Refine=new Jbig2Integer(mq).Required,Dw=new Jbig2Integer(mq).Required,Dh=new Jbig2Integer(mq).Required,
            Dx=new Jbig2Integer(mq).Required,Dy=new Jbig2Integer(mq).Required,BitmapDecoder=()=>mq,
            SymbolId=()=>
            {
                int id=1;
                for (int i=0;i<bits;i++) id=2*id+mq.Bit(ref ids[id]);
                return id-ids.Length;
            }
        };
    }

    internal void Configure(int template, ReadOnlySpan<byte> offsets,byte[]? contexts=null)
    {
        Template=template;
        States=contexts??new byte[template==0?8192:1024];
        if (template==0)
        {
            Adaptive=((sbyte)offsets[0],(sbyte)offsets[1],(sbyte)offsets[2],(sbyte)offsets[3]);
            if (Adaptive.Item2>0 || Adaptive.Item2==0 && Adaptive.Item1>=0) throw new InvalidDataException("Invalid refinement template.");
        }
    }

    internal Jbig2Symbol Refined(Jbig2Symbol source,int width,int height,int dx,int dy,long budget,System.Threading.CancellationToken cancellation)
    {
        if (width<1 || height<1 || width>250000) throw new InvalidDataException("Invalid refined symbol size.");
        var bitmap=Jbig2Refinement.Bitmap(BitmapDecoder(),States,Template,false,Adaptive,width,height,source.Bits,(source.Width+7)/8,
            0,0,source.Width,source.Height,dx,dy,budget,cancellation);
        return new(width,height,bitmap);
    }
}
