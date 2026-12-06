using System;
using System.Collections.Generic;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfCalibratedColor
{
    private readonly bool _lab;
    private readonly double[] _white,_gamma,_matrix;
    private readonly double _l,_m,_s;
    internal int Channels { get; }
    internal double[] Range { get; }

    internal PdfCalibratedColor(PdfDocument doc,List<object> space)
    {
        _lab=Equals(space[0],"/Lab");
        Channels=Equals(space[0],"/CalGray")?1:3;
        var dict=doc.Dictionary(space[1]);
        _white=PdfShadingFunction.Numbers(doc,dict["/WhitePoint"],3);
        if (_white[0]<=0 || _white[1]!=1 || _white[2]<=0) throw new InvalidDataException("Invalid calibrated white point.");
        _gamma=dict.TryGetValue("/Gamma",out var gamma)?Channels==1?[doc.Number(gamma)]:PdfShadingFunction.Numbers(doc,gamma,3):[1,1,1];
        foreach (double g in _gamma) if (g<=0) throw new InvalidDataException("Invalid calibrated gamma.");
        _matrix=dict.TryGetValue("/Matrix",out var matrix)?PdfShadingFunction.Numbers(doc,matrix,9):[1,0,0,0,1,0,0,0,1];
        var ab=dict.TryGetValue("/Range",out var bounds)?PdfShadingFunction.Numbers(doc,bounds,4):[-100,100,-100,100];
        Range=_lab?[0,100,ab[0],ab[1],ab[2],ab[3]]:Channels==1?[0,1]:[0,1,0,1,0,1];
        for (int i=0;i<Range.Length;i+=2) if (Range[i]>Range[i+1]) throw new InvalidDataException("Invalid calibrated color range.");
        // Bradford chromatic adaptation from the PDF white point to sRGB D65.
        (_l,_m,_s)=Lms(_white[0],1,_white[2]);
        var target=Lms(.95047,1,1.08883);
        _l=target.L/_l;_m=target.M/_m;_s=target.S/_s;
    }

    private static (double L,double M,double S) Lms(double x,double y,double z)=>
        (.8951*x+.2664*y-.1614*z,-.7502*x+1.7135*y+.0367*z,.0389*x-.0685*y+1.0296*z);

    internal int Convert(ReadOnlySpan<double> input)
    {
        if (Channels==1) return PdfRgbProfile.Encode(Math.Pow(Math.Clamp(input[0],0,1),_gamma[0]))*0x010101;
        double x,y,z;
        if (_lab)
        {
            double m=(Math.Clamp(input[0],0,100)+16)/116;
            static double F(double t)=>t>=6d/29?t*t*t:108d/841*(t-4d/29);
            x=_white[0]*F(m+Math.Clamp(input[1],Range[2],Range[3])/500);
            y=F(m);z=_white[2]*F(m-Math.Clamp(input[2],Range[4],Range[5])/200);
        }
        else
        {
            double a=Math.Pow(Math.Clamp(input[0],0,1),_gamma[0]),b=Math.Pow(Math.Clamp(input[1],0,1),_gamma[1]);
            double c=Math.Pow(Math.Clamp(input[2],0,1),_gamma[2]);
            x=_matrix[0]*a+_matrix[3]*b+_matrix[6]*c;
            y=_matrix[1]*a+_matrix[4]*b+_matrix[7]*c;
            z=_matrix[2]*a+_matrix[5]*b+_matrix[8]*c;
        }
        var cone=Lms(x,y,z);
        double l=cone.L*_l,middle=cone.M*_m,s=cone.S*_s;
        x=.9869929*l-.1470543*middle+.1599627*s;
        y=.4323053*l+.5183603*middle+.0492912*s;
        z=-.0085287*l+.0400428*middle+.9684867*s;
        return PdfRgbProfile.Encode(3.2404542*x-1.5371385*y-.4985314*z)<<16 |
            PdfRgbProfile.Encode(-.969266*x+1.8760108*y+.041556*z)<<8 |
            PdfRgbProfile.Encode(.0556434*x-.2040259*y+1.0572252*z);
    }
}
