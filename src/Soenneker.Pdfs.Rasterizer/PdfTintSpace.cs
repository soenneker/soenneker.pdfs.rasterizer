using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfTintSpace
{
    internal int Channels { get; }
    internal bool Invisible { get; }
    private readonly PdfVectorFunction _function;
    private readonly PdfRgbProfile? _profile;
    private readonly int _alternate;
    private readonly PdfCalibratedColor? _calibrated;

    internal PdfTintSpace(PdfDocument doc,List<object> space,Func<object,byte[]> read)
    {
        Channels=Count(doc,space);
        Invisible=Equals(space[0],"/Separation")?Equals(doc.Resolve(space[1]),"/None"):
            doc.ArrayValue(space[1]).TrueForAll(x=>Equals(doc.Resolve(x),"/None"));
        var alternate=doc.Resolve(space[2]);
        if (alternate is List<object> {Count:2} cie && cie[0] is "/Lab" or "/CalGray" or "/CalRGB") _calibrated=new(doc,cie);
        _alternate=_calibrated?.Channels??alternate switch
        {
            "/DeviceGray"=>1,"/DeviceRGB"=>3,"/DeviceCMYK"=>4,
            List<object> list when list.Count==2 && Equals(list[0],"/ICCBased")=>PdfSampledImage.ChannelCount(doc,list),
            _=>throw new NotSupportedException("Unsupported tint alternate color space.")
        };
        if (_calibrated==null && alternate is List<object> icc) _profile=PdfRgbProfile.Load(doc,icc[1],_alternate,read);
        _function=new PdfShadingFunction(read).ParseVector(doc,space[3],Channels,_alternate);
    }

    internal static int Count(PdfDocument doc,List<object> space)
    {
        if (space.Count is <4 or >5) throw new InvalidDataException("Invalid tint color space.");
        if (Equals(space[0],"/Separation")) return 1;
        int count=doc.ArrayValue(space[1]).Count;
        return count is >=1 and <=32?count:throw new InvalidDataException("Invalid DeviceN colorant count.");
    }

    internal int Convert(ReadOnlySpan<double> input)
    {
        Span<double> output=stackalloc double[_alternate];
        _function(input,output);
        if (_calibrated!=null) return _calibrated.Convert(output);
        if (_profile==null) return PdfShadingFunction.Color(output);
        int packed=0;
        foreach (var value in output) packed=(packed<<8)|(int)Math.Floor(Math.Clamp(value,0,1)*255+.5);
        return _profile.Convert(_alternate==1?packed*0x010101:packed);
    }
}
