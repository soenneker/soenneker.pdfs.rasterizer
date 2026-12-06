using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfSampledImage
{
    private byte[] _samples;
    private readonly int[]? _palette;
    private readonly PdfRgbProfile? _profile;
    private readonly PdfTintSpace? _tint;
    private readonly PdfCalibratedColor? _calibrated;
    private readonly int _bits, _maximum;
    private int _stride;
    private readonly bool _plainSamples;
    private readonly float[] _decode;
    private readonly bool _directRgb;
    private readonly int[]? _keyMask;
    internal int Width { get; private set; }
    internal int Height { get; private set; }
    internal int Channels { get; }
    internal bool CanCopyOpaqueRows => !_interpolate && !HasShapeMask && _opacity == null && _matte == null;
    internal byte[]? PackedRgb => _directRgb && _profile == null ? _samples : null;
    internal int OpaqueTexel(int x, int y) => Texel(x, y, out _);
    internal bool Stencil { get; }
    internal bool HasShapeMask => Stencil || _keyMask!=null || _tint?.Invisible==true;
    private readonly bool _interpolate;
    private readonly byte[]? _opacity;
    private double[]? _matte;
    private PdfSampledImage? _matteMask;

    internal void SetMatte(double[] matte,PdfSampledImage mask)
    {
        if (Width!=mask.Width || Height!=mask.Height || matte.Length!=Channels)
            throw new InvalidDataException("Image and matte mask dimensions differ.");
        _matte=matte;
        _matteMask=mask;
    }

    internal PdfSampledImage(PdfDocument doc, Dictionary<string, object> header, byte[] samples, Func<object, byte[]> readStream)
    {
        // Rasterization selects the base image for the screen appearance.
        _interpolate=header.TryGetValue("/Interpolate",out var interpolate) && Equals(doc.Resolve(interpolate),"true");
        _opacity=header.GetValueOrDefault("DecodedJpxOpacity") as byte[];
        Stencil = header.TryGetValue("/ImageMask", out var stencil) && Equals(doc.Resolve(stencil), "true");
        object space = Stencil ? "/DeviceGray" : doc.Resolve(header["/ColorSpace"]);
        Channels = ChannelCount(doc, space);
        if (space is List<object> { Count: 4 } indexed && Equals(indexed[0], "/Indexed"))
        {
            if (Stencil) throw new InvalidDataException("Unexpected palette on stencil.");
            _palette = Palette(doc, indexed, readStream);
        }
        else if (space is List<object> {Count:2} cie && cie[0] is "/Lab" or "/CalGray" or "/CalRGB") _calibrated=new(doc,cie);
        else if (space is List<object> tint && tint[0] is "/Separation" or "/DeviceN")
            _tint=new PdfTintSpace(doc,tint,readStream);
        else if (space is List<object> list)
        {
            _profile = PdfRgbProfile.Load(doc, list[1], Channels, readStream);
        }
        else _profile=header.GetValueOrDefault("DecodedJpxProfile") as PdfRgbProfile;
        Width = Integer(doc, header["/Width"]);
        Height = Integer(doc, header["/Height"]);
        _bits = header.TryGetValue("/BitsPerComponent", out var bpc) ? Integer(doc, bpc) : Stencil ? 1 : 0;
        if (_bits is not (1 or 2 or 4 or 8 or 16) || Stencil && _bits != 1)
            throw new NotSupportedException("Unsupported image bit depth.");
        _maximum = (1 << _bits) - 1;
        if (Width < 1 || Height < 1) throw new InvalidDataException("Invalid PDF image dimensions.");
        _stride = checked((int)(((long)Width * Channels * _bits + 7) / 8));
        // Image dimensions define the usable rows. Some streams include their trailing line ending in Length.
        if ((long)_stride * Height > samples.Length) throw new InvalidDataException("Truncated image samples.");
        _samples = samples;
        _decode = header.TryGetValue("/Decode", out var decode) ? doc.ArrayValue(decode).Select(doc.Number).ToArray()
            : _calibrated!=null ? Array.ConvertAll(_calibrated.Range,v=>(float)v) : _tint!=null ? Enumerable.Range(0,2*Channels).Select(i=>(float)(i%2)).ToArray() : _palette != null ? [0, _maximum] : Channels == 1 ? [0, 1] : Channels == 4 ? [0, 1, 0, 1, 0, 1, 0, 1] : [0, 1, 0, 1, 0, 1];
        if (_decode.Length != 2 * Channels) throw new InvalidDataException("Invalid image decode array.");
        if (header.TryGetValue("/Mask", out var mask) && doc.Resolve(mask) is List<object> key)
        {
            _keyMask = key.Select(v => Integer(doc, v)).ToArray();
            if (_keyMask.Length != 2 * Channels) throw new InvalidDataException("Invalid image color key.");
        }
        _directRgb = _calibrated==null && _tint==null && Channels == 3 && _bits == 8 && _keyMask == null && _palette == null &&
            _decode[0] == 0 && _decode[1] == 1 && _decode[2] == 0 && _decode[3] == 1 && _decode[4] == 0 && _decode[5] == 1;
        _plainSamples = space is ("/DeviceGray" or "/DeviceRGB") && _bits == 8 && !Stencil && _opacity == null &&
            _profile == null && _keyMask == null && _decode[0] == 0 && _decode[1] == 1 && (Channels == 1 || _directRgb);
    }

    // Box-filter before reducing a scan. Point samples at thumbnail scale can lose entire stems of text.
    internal void ReduceForDisplay(float displayWidth, float displayHeight, long availableBytes,
        long availableWork, System.Threading.CancellationToken cancellation, Action<long> spend)
    {
        if (!_plainSamples || _matte != null) return;
        while ((Width & 1) == 0 && (Height & 1) == 0 && Width / 2 >= displayWidth && Height / 2 >= displayHeight)
        {
            int width = Width / 2, height = Height / 2;
            int stride = width * Channels;
            int length = stride * height;
            if (width == 0 || height == 0 || length > availableBytes || _samples.Length > availableWork) return;
            spend(_samples.Length);
            availableWork -= _samples.Length;
            availableBytes -= length;
            var reduced = GC.AllocateUninitializedArray<byte>(length);
            for (int y = 0; y < height; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                int src = 2 * y * _stride;
                int dest = y * stride;
                for (int x = 0; x < width; x++, src += 2 * Channels)
                {
                    for (int c = 0; c < Channels; c++)
                    {
                        int i = src + c;
                        reduced[dest++] = (byte)((_samples[i] + _samples[i + Channels] +
                            _samples[i + _stride] + _samples[i + _stride + Channels] + 2) / 4);
                    }
                }
            }
            _samples = reduced;
            Width = width;
            Height = height;
            _stride = stride;
        }
    }

    internal static int ChannelCount(PdfDocument doc, object space) => space switch
    {
        "/DeviceGray" => 1,
        "/DeviceRGB" => 3,
        "/DeviceCMYK" => 4,
        List<object> {Count:2} cie when cie[0] is "/Lab" or "/CalRGB"=>3,
        List<object> {Count:2} gray when Equals(gray[0],"/CalGray")=>1,
        List<object> tint when tint.Count>=4 && tint[0] is "/Separation" or "/DeviceN"=>PdfTintSpace.Count(doc,tint),
        List<object> indexed when indexed.Count == 4 && Equals(indexed[0], "/Indexed") => 1,
        List<object> list when list.Count == 2 && Equals(list[0], "/ICCBased") && Integer(doc, doc.Dictionary(list[1])["/N"]) is int channels and (1 or 3 or 4) => channels,
        _ => throw new NotSupportedException("Unsupported image color space.")
    };

    internal static int[] Palette(PdfDocument doc, List<object> indexed, Func<object, byte[]> readStream)
    {
        int size = checked(Integer(doc, indexed[2]) + 1);
        if (size is < 1 or > 256) throw new InvalidDataException("Invalid indexed color count.");
        object space = doc.Resolve(indexed[1]);
        if (space is List<object> nested && nested[0] is "/Pattern" or "/Indexed") throw new InvalidDataException("Invalid indexed base space.");
        int channels=ChannelCount(doc,space);
        var lookup = doc.Resolve(indexed[3]);
        byte[] bytes;
        if (lookup is Memory<byte> literal)
        {
            if (literal.Length > 65536) throw new InvalidDataException("Oversized palette string.");
            var reader = new PdfReader(literal.ToArray(), doc.Budget);
            bytes = System.Text.Encoding.Latin1.GetBytes(reader.ReadString(reader.Token()));
        }
        else bytes = readStream(indexed[3]);
        if (bytes.Length < size * channels) throw new InvalidDataException("Truncated indexed color table.");
        if (bytes.Length>size*channels) Array.Resize(ref bytes,size*channels);
        var table=new PdfSampledImage(doc,new Dictionary<string,object> {["/ColorSpace"]=space,
            ["/Width"]=size.ToString(System.Globalization.CultureInfo.InvariantCulture),["/Height"]="1",["/BitsPerComponent"]="8"},bytes,readStream);
        var palette=new int[size];
        for (int i=0;i<size;i++) palette[i]=table.Texel(i,0,out _);
        return palette;
    }

    private static int Integer(PdfDocument doc, object value)
    {
        float n = doc.Number(value);
        if (n != MathF.Truncate(n)) throw new InvalidDataException("Expected an integer image parameter.");
        return checked((int)n);
    }

    internal int Color(float u,float v,out int opacity,bool ignoreMask=false)
    {
        float x=u*Width,y=(1-v)*Height;
        if (!_interpolate)
            return Sample(Math.Min((int)x,Width-1),Math.Min((int)y,Height-1),ignoreMask,out opacity);
        x=Math.Clamp(x-.5f,0,Width-1);
        y=Math.Clamp(y-.5f,0,Height-1);
        int left=(int)x,top=(int)y,right=Math.Min(left+1,Width-1),bottom=Math.Min(top+1,Height-1);
        float dx=x-left,dy=y-top;
        int a=Sample(left,top,ignoreMask,out int aa),b=Sample(right,top,ignoreMask,out int ab);
        int c=Sample(left,bottom,ignoreMask,out int ac),d=Sample(right,bottom,ignoreMask,out int ad);
        float wa=(1-dx)*(1-dy)*aa,wb=dx*(1-dy)*ab,wc=(1-dx)*dy*ac,wd=dx*dy*ad;
        float sum=wa+wb+wc+wd;
        opacity=Math.Clamp((int)(sum+.5f),0,255);
        if (opacity==0 || Stencil) return 0;
        int Channel(int shift) => Math.Clamp((int)((wa*((a>>shift)&255)+wb*((b>>shift)&255)+
            wc*((c>>shift)&255)+wd*((d>>shift)&255))/sum+.5f),0,255);
        return Channel(16)<<16 | Channel(8)<<8 | Channel(0);
    }

    private int Sample(int x,int y,bool ignoreMask,out int opacity)
    {
        int rgb=Texel(x,y,out bool transparent);
        opacity=transparent && !ignoreMask?0:_opacity==null?255:_opacity[y*Width+x];
        return rgb;
    }

    private int Texel(int x,int y,out bool transparent)
    {
        if (_directRgb && _matte==null)
        {
            int pos = y * _stride + x * 3;
            int rgb = _samples[pos] << 16 | _samples[pos+1] << 8 | _samples[pos+2];
            transparent = false;
            return _profile?.Convert(rgb) ?? rgb;
        }
        double maskAlpha=_matteMask==null?1:(_matteMask.Texel(x,y,out _) & 255)/255d;
        Span<double> tints=stackalloc double[_tint==null && _calibrated==null?0:Channels];
        int result = 0;
        transparent = _keyMask != null;
        for (int c = 0; c < Channels; c++)
        {
            long bit = ((long)x * Channels + c) * _bits;
            int pos = y * _stride + (int)(bit / 8);
            int raw = _bits switch
            {
                16 => _samples[pos] * 256 + _samples[pos + 1],
                8 => _samples[pos],
                _ => (_samples[pos] >> (8 - _bits - (int)(bit % 8))) & _maximum
            };
            if (_keyMask != null) transparent &= raw >= _keyMask[c * 2] && raw <= _keyMask[c * 2 + 1];
            double normalized = (1 - raw / (double)_maximum) * _decode[2 * c] + raw / (double)_maximum * _decode[2 * c + 1];
            if (_matte!=null && maskAlpha>0) normalized=_matte[c]+(normalized-_matte[c])/maskAlpha;
            if (_calibrated!=null) {tints[c]=normalized;continue;}
            if (_tint!=null) {tints[c]=Math.Clamp(normalized,0,1);continue;}
            if (_palette != null) return _palette[(int)Math.Clamp(Math.Floor(normalized + .5), 0, _palette.Length - 1)];
            int component = (int)Math.Floor(Math.Clamp(normalized, 0, 1) * 255 + .5);
            if (Stencil) transparent = component >= 128;
            result = result * 256 + component;
        }
        if (_calibrated!=null) return _calibrated.Convert(tints);
        if (_tint!=null) {transparent|=_tint.Invisible;return _tint.Convert(tints);}
        if (Channels == 4) return _profile?.Convert(result) ?? DeviceCmyk.ToRgb((int)((uint)result >> 24), (result >> 16) & 255, (result >> 8) & 255, result & 255);
        if (Channels == 1) result *= 0x010101;
        return _profile?.Convert(result) ?? result;
    }
}
