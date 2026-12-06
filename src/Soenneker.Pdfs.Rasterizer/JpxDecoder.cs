using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

// JPEG 2000 Part 1 packet decoding and inverse discrete wavelet transforms.
internal sealed class JpxDecoder(int width, int height, long budget, CancellationToken cancellation)
{
    private int _channels, _levels, _blockWidth, _blockHeight, _transform;
    private int _layers, _progression, _blockStyle;
    private bool _reversible, _sop, _eph;
    private byte[] _precincts = [];
    private JpxQuantization? _quantization;
    private JpxQuantization?[] _componentQuantization = [];
    private int[] _precision = [], _dx = [], _dy = [];
    private int[] _roiShifts = [];
    private bool _subsampled;
    private JpxDecoder?[] _componentCoding = [];
    internal bool HasMixedPrecision { get; private set; }
    private static int U16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16BigEndian(data);
    private static int U32(ReadOnlySpan<byte> data) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(data));
    internal byte[]? Opacity { get; private set; }
    internal PdfRgbProfile? Profile { get; private set; }
    internal int Channels => _channels;
    internal int Precision { get; private set; }
    internal int SampleBits => Precision switch {1 or 2 or 4 => Precision, <=8 => 8, _ => 16};
    private int SampleBytes => Precision <= 8 ? 1 : 2;

    internal byte[] Decode(ReadOnlyMemory<byte> source,int maskMode=0,int explicitChannels=0)
    {
        int colorSpace = 0, colorChannels = explicitChannels;
        bool foundColor = false;
        JpxChannelMap? channelMap=null;
        if (!source.Span.StartsWith(new byte[] { 255, 79 }))
        {
            ReadOnlyMemory<byte> codestream = default;
            for (int pos = 0; pos < source.Length;)
            {
                var box = Box(source, ref pos, out var type);
                if (type == 0x6a703263) { if (!codestream.IsEmpty) throw new NotSupportedException("Multiple JP2 codestreams."); codestream = box; }
                if (type != 0x6a703268) continue;
                for (int h = 0; h < box.Length;)
                {
                    var entry = Box(box, ref h, out int kind);
                    if (kind == 0x636f6c72 && !foundColor && explicitChannels==0)
                    {
                        foundColor=true;
                        if (entry.Length<7) throw new InvalidDataException("Truncated JP2 color specification.");
                        if (entry.Span[0]==1)
                        {
                            colorSpace=U32(entry.Span[3..]);
                            colorChannels=colorSpace switch {16 or 18=>3,17=>1,_=>throw new NotSupportedException("Unsupported JP2 enumerated color space.")};
                        }
                        else if (entry.Span[0] is 2 or 3)
                        {
                            var icc=entry[3..];
                            if (icc.Length<132 || icc.Length>budget) throw new InvalidDataException("Invalid JP2 color profile length.");
                            var signature=icc.Span.Slice(16,4);
                            colorChannels=signature.SequenceEqual("GRAY"u8)?1:signature.SequenceEqual("RGB "u8)?3:
                                signature.SequenceEqual("CMYK"u8)?4:throw new NotSupportedException("Unsupported JP2 ICC space.");
                            Profile=new PdfRgbProfile(icc.ToArray(),colorChannels);
                        }
                        else throw new NotSupportedException("Unsupported JP2 color specification method.");
                    }
                    if (kind is 0x70636c72 or 0x636d6170 or 0x63646566) (channelMap??=new()).Box(kind,entry);
                }
            }
            source = codestream;
        }
        byte[] Finish(byte[] pixels)
        {
            if (channelMap!=null || maskMode!=0)
            {
                int colors=colorChannels!=0?colorChannels:_channels-(maskMode!=0?1:0);
                pixels=(channelMap??new()).Apply(pixels,checked(width*height),_precision,SampleBits,colors,maskMode,budget,
                    out int precision,out bool mixed,out var opacity,cancellation);
                Precision=precision;HasMixedPrecision=mixed;Opacity=opacity;_channels=colors;
            }
            if (colorSpace==18)
            {
                int step=SampleBytes, maximum=(1<<SampleBits)-1, center=1<<(SampleBits-1);
                int Read(int offset) => step==1?pixels[offset]:U16(pixels.AsSpan(offset));
                void Write(int offset,double value)
                {
                    int sample=(int)Math.Clamp(Math.Floor(value+.5),0,maximum);
                    if (step==1) pixels[offset]=(byte)sample;
                    else BinaryPrimitives.WriteUInt16BigEndian(pixels.AsSpan(offset),(ushort)sample);
                }
                for (int i=0;i<pixels.Length;i+=step*3)
                {
                    if ((i&4095)==0) cancellation.ThrowIfCancellationRequested();
                    int y=Read(i),cb=Read(i+step)-center,cr=Read(i+2*step)-center;
                    Write(i,y+1.402*cr);
                    Write(i+step,y-.344136*cb-.714136*cr);
                    Write(i+2*step,y+1.772*cb);
                }
            }
            return PackSamples(pixels);
        }
        var data = source.Span;
        if (U16(data) != 0xff4f) throw new InvalidDataException("Missing JPEG 2000 codestream.");
        int tileEnd=0,tile=-1,tw=0,th=0,gridX=0,gridY=0,imageX=0,imageY=0,columns=0,totalParts=0;
        JpxTileParts?[] tiles = [];
        byte[]? result=null;
        JpxTileParts? current=null;
        bool siz = false, cod = false, qcd = false;
        for (int pos = 2; pos < data.Length;)
        {
            int marker = U16(data[pos..]); pos += 2;
            if(marker==0xffd9)
            {
                if(pos!=data.Length || current!=null || result==null)
                    throw new InvalidDataException("Incomplete JPEG 2000 tile grid.");
                double[][]? assembled = null;
                if (_subsampled && tiles.Length > 1)
                {
                    assembled = new double[_channels][];
                    for (int c = 0; c < _channels; c++)
                        assembled[c] = new double[checked((Ceil(imageX+width,_dx[c])-Ceil(imageX,_dx[c])) * (Ceil(imageY+height,_dy[c])-Ceil(imageY,_dy[c])))];
                }
                for (tile = 0; tile < tiles.Length; tile++)
                {
                    var parts = tiles[tile];
                    if (parts == null || parts.Expected != 0 && parts.Packets.Count != parts.Expected)
                        throw new InvalidDataException("Missing JPEG 2000 tile part.");
                    int tx=checked(gridX+tile%columns*tw),ty=checked(gridY+tile/columns*th);
                    int ex=(int)Math.Min((long)imageX+width,(long)tx+tw),ey=(int)Math.Min((long)imageY+height,(long)ty+th);
                    tx=Math.Max(tx,imageX);ty=Math.Max(ty,imageY);
                    var planes=parts.Decoder.DecodeTile(parts.Packets,tx,ty,ex,ey);
                    if (assembled != null)
                    {
                        for (int c = 0; c < _channels; c++)
                        {
                            int left=Ceil(tx,_dx[c]), top=Ceil(ty,_dy[c]);
                            int tileWidth=Ceil(ex,_dx[c])-left, tileHeight=Ceil(ey,_dy[c])-top;
                            int stride=Ceil(imageX+width,_dx[c])-Ceil(imageX,_dx[c]);
                            int start=(top-Ceil(imageY,_dy[c]))*stride+left-Ceil(imageX,_dx[c]);
                            for (int row=0; row<tileHeight; row++)
                                planes[c].AsSpan(row*tileWidth,tileWidth).CopyTo(assembled[c].AsSpan(start+row*stride,tileWidth));
                        }
                        continue;
                    }
                    var pixels=parts.Decoder.ColorPixels(planes,tx,ty,ex,ey);
                    if (tiles.Length == 1) return Finish(pixels);
                    int rowBytes=checked((ex-tx)*_channels*SampleBytes);
                    for(int y=ty;y<ey;y++)
                        pixels.AsSpan((y-ty)*rowBytes,rowBytes).CopyTo(result.AsSpan(((y-imageY)*width+tx-imageX)*_channels*SampleBytes,rowBytes));
                }
                return Finish(assembled == null ? result : ColorPixels(assembled,imageX,imageY,imageX+width,imageY+height));
            }
            if(marker==0xff93)
            {
                if(!siz || !cod || !qcd || current==null || tileEnd<pos || tileEnd>data.Length-2)
                    throw new InvalidDataException("Invalid JPEG 2000 tile bounds.");
                if(channelMap==null && maskMode==0 && colorChannels!=0 && _channels!=colorChannels) throw new InvalidDataException("JP2 channel count mismatch.");
                current.Packets.Add(source.Slice(pos,tileEnd-pos));
                pos=tileEnd;current=null;continue;
            }
            int size = U16(data[pos..]);
            var body = data.Slice(pos + 2, size - 2); pos += size;
            switch (marker)
            {
                case 0xff51:
                    imageX=U32(body[10..]);imageY=U32(body[14..]);
                    int xmax=U32(body[2..]),ymax=U32(body[6..]);
                    if(siz || width<=0 || height<=0 || xmax-imageX!=width || ymax-imageY!=height)
                        throw new InvalidDataException("JPEG 2000 image size mismatch.");
                    tw=U32(body[18..]);th=U32(body[22..]);gridX=U32(body[26..]);gridY=U32(body[30..]);
                    if(tw<=0 || th<=0 || gridX>imageX || gridY>imageY || (long)gridX+tw<=imageX || (long)gridY+th<=imageY)
                        throw new InvalidDataException("Invalid JPEG 2000 tile grid.");
                    columns=Ceil(xmax-gridX,tw);
                    int count=checked(columns*Ceil(ymax-gridY,th));
                    if(count>65535) throw new InvalidDataException("Too many JPEG 2000 tiles.");
                    tiles=new JpxTileParts[count];
                    _channels = U16(body[34..]);
                    if (_channels is <1 or >5) throw new NotSupportedException("Unsupported JPEG 2000 channel count.");
                    if ((long)width * height * _channels * 32 > budget) throw new InvalidDataException("JPEG 2000 working set exceeds budget.");
                    _precision = new int[_channels]; _dx = new int[_channels]; _dy = new int[_channels];
                    _roiShifts = new int[_channels];
                    _componentCoding = new JpxDecoder?[_channels];
                    _componentQuantization = new JpxQuantization?[_channels];
                    for (int i = 0; i < _channels; i++)
                    {
                        var component = body.Slice(36 + 3 * i, 3);
                        int bits = _precision[i] = (component[0] & 127) + 1;
                        if (bits > 16) throw new NotSupportedException("JPEG 2000 precision above 16 bits.");
                        Precision = Math.Max(Precision, bits);
                        HasMixedPrecision |= bits != _precision[0];
                        _dx[i]=component[1]; _dy[i]=component[2];
                        if (_dx[i]==0 || _dy[i]==0) throw new InvalidDataException("Invalid JPEG 2000 sampling interval.");
                        _subsampled |= _dx[i]!=1 || _dy[i]!=1;
                    }
                    result=count == 1 || _subsampled ? [] : new byte[checked(width*height*_channels*SampleBytes)];siz = true; break;
                case 0xff52:
                    if (current?.Packets.Count > 0) throw new InvalidDataException("Late JPEG 2000 coding style.");
                    (current?.Decoder ?? this).Coding(body);
                    if (current != null) Array.Clear(current.Decoder._componentCoding);
                    cod = true; break;
                case 0xff53:
                    if (!siz || body.Length < 7 || body[0] >= _channels || current?.Packets.Count > 0)
                        throw new InvalidDataException("Invalid JPEG 2000 component coding style.");
                    var target = current?.Decoder ?? this;
                    var componentStyle = (JpxDecoder)target.MemberwiseClone();
                    componentStyle.ComponentCoding(body[1], body[2..]);
                    target._componentCoding[body[0]] = componentStyle;
                    break;
                case 0xff5c:
                    if (current?.Packets.Count > 0) throw new InvalidDataException("Late JPEG 2000 quantization.");
                    var decoder = current?.Decoder ?? this;
                    decoder._quantization = new JpxQuantization(body);
                    if (current != null) Array.Clear(decoder._componentQuantization);
                    qcd = true; break;
                case 0xff5d:
                    if (!siz || body.IsEmpty || body[0] >= _channels || current?.Packets.Count > 0)
                        throw new InvalidDataException("Invalid JPEG 2000 component quantization.");
                    (current?.Decoder ?? this)._componentQuantization[body[0]] = new JpxQuantization(body[1..]);
                    break;
                case 0xff5e:
                    if (!siz || body.Length != 3 || body[0] >= _channels || body[1] != 0 || current?.Packets.Count > 0)
                        throw new InvalidDataException("Invalid JPEG 2000 region-of-interest marker.");
                    (current?.Decoder ?? this)._roiShifts[body[0]] = body[2];
                    break;
                case 0xff90:
                    tile=U16(body);
                    if(body.Length!=8 || !siz || !cod || !qcd || current!=null || (uint)tile>=tiles.Length)
                        throw new InvalidDataException("Invalid JPEG 2000 tile header.");
                    if (tiles[tile] == null)
                    {
                        var tileDecoder = (JpxDecoder)MemberwiseClone();
                        tileDecoder._roiShifts = (int[])_roiShifts.Clone();
                        tileDecoder._componentCoding = (JpxDecoder?[])_componentCoding.Clone();
                        tileDecoder._componentQuantization = (JpxQuantization?[])_componentQuantization.Clone();
                        tiles[tile] = new JpxTileParts(tileDecoder);
                    }
                    current = tiles[tile]!;
                    if (++totalParts > 262144 || current.Packets.Count != body[6] || body[6] == 255 ||
                        body[7] != 0 && (body[7] < body[6] || current.Expected != 0 && current.Expected != body[7]))
                        throw new InvalidDataException("Invalid JPEG 2000 tile-part sequence.");
                    if (body[7] != 0) current.Expected = body[7];
                    // Some encoders write the final zero-based index in TNsot. All parts must still be consecutive.
                    if (body[7] != 0 && body[7] == body[6]) current.Expected++;
                    int part = U32(body[2..]); tileEnd = part == 0 ? data.Length - 2 : checked(pos - size - 2 + part); break;
                case 0xff55: // Tile-part length hints.
                case 0xff57: // Main-header packet length hints.
                case 0xff58: // Tile-header packet length hints.
                case 0xff64: break;
                default: throw new NotSupportedException($"Unsupported JPEG 2000 marker {marker:X4}.");
            }
        }
        throw new InvalidDataException("Missing JPEG 2000 tile data.");
    }

    private void Coding(ReadOnlySpan<byte> body)
    {
        if (body.Length < 10 || body[0] > 7 || body[1] > 4 || U16(body[2..]) == 0 || body[4] > 1 || body[9] > 1)
            throw new NotSupportedException("Unsupported JPEG 2000 coding style.");
        _sop=(body[0] & 2)!=0; _eph=(body[0] & 4)!=0;
        _layers=U16(body[2..]);_progression=body[1];_transform=body[4];
        ComponentCoding(body[0] & 1, body[5..]);
    }

    private void ComponentCoding(int flags, ReadOnlySpan<byte> parameters)
    {
        _levels = parameters[0];
        if (flags > 1 || parameters.Length != 5 + (flags != 0 ? _levels + 1 : 0))
            throw new InvalidDataException("Invalid component precinct sizes.");
        _blockStyle=parameters[3];
        if (_blockStyle > 63 || parameters[4] > 1) throw new NotSupportedException("JPEG 2000 code-block coding style.");
        _reversible = parameters[4] == 1;
        _precincts = parameters[5..].ToArray();
        if (_levels > 16 || parameters[1] > 8 || parameters[2] > 8 || parameters[1] + parameters[2] > 8)
            throw new InvalidDataException("Invalid JPEG 2000 block dimensions.");
        _blockWidth = 1 << (parameters[1] + 2); _blockHeight = 1 << (parameters[2] + 2);
    }

    private static ReadOnlyMemory<byte> Box(ReadOnlyMemory<byte> data, ref int pos, out int type)
    {
        int length = U32(data.Span[pos..]); type = U32(data.Span[(pos + 4)..]);
        if (length == 0) length = data.Length - pos;
        int header = 8;
        if (length == 1)
        {
            length = checked((int)BinaryPrimitives.ReadUInt64BigEndian(data.Span[(pos + 8)..]));
            header = 16;
        }
        if (length < header || length > data.Length - pos) throw new InvalidDataException("Invalid JP2 box length.");
        var body = data.Slice(pos + header, length - header); pos += length; return body;
    }

    private static int Ceil(int value,int divisor) => (int)(((long)value+divisor-1)/divisor);

    private double[][] DecodeTile(List<ReadOnlyMemory<byte>> parts,int tx,int ty,int ex,int ey)
    {
        if (_transform != 0 && _channels != 3) throw new InvalidDataException("Invalid JPEG 2000 component metadata.");
        var coding = new JpxDecoder[_channels];
        int maxLevels = 0;
        var quant = new JpxQuantization[_channels];
        for (int c = 0; c < _channels; c++)
        {
            quant[c] = _componentQuantization[c] ?? _quantization ?? throw new InvalidDataException("Missing quantization.");
            coding[c] = _componentCoding[c] ?? this;
            maxLevels = Math.Max(maxLevels,coding[c]._levels);
            quant[c].Validate(coding[c]._levels);
            if (_transform != 0 && (_subsampled || coding[c]._reversible != (_componentCoding[0] ?? this)._reversible))
                throw new NotSupportedException("JPEG 2000 transform with incompatible components.");
        }
        int part = 0, sequence = 0;
        var packets = new JpxPacketReader(parts[0]);
        var bands = new List<JpxPacketBand>[maxLevels+1,_channels];
        var packetsByPosition = new List<JpxPrecinct>();
        long totalBlocks=0;
        for(int r=0;r<=maxLevels;r++)
        {
            for(int c=0;c<_channels;c++)
            {
                var style = coding[c];
                if (r > style._levels) continue;
                int divisor=1<<(style._levels-r);
                int rx=Ceil(Ceil(tx,_dx[c]),divisor), ry=Ceil(Ceil(ty,_dy[c]),divisor);
                int right=Ceil(Ceil(ex,_dx[c]),divisor), bottom=Ceil(Ceil(ey,_dy[c]),divisor);
                int size=style._precincts.Length==0?255:style._precincts[r];
                int pw=1<<(size&15),ph=1<<(size>>4);
                if(r>0 && (pw==1 || ph==1)) throw new InvalidDataException("Invalid JPEG 2000 detail precinct size.");
                List<JpxPacketBand> list=bands[r,c]=[];
                if(rx==right || ry==bottom) continue;
                for(long gy=ry/ph*(long)ph;gy<bottom;gy+=ph)
                for(long gx=rx/pw*(long)pw;gx<right;gx+=pw)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if(packetsByPosition.Count>=250000 || ((long)packetsByPosition.Count+1)*128>budget)
                        throw new InvalidDataException("JPEG 2000 precinct state exceeds budget.");
                    int left=Math.Max(rx,(int)gx),top=Math.Max(ry,(int)gy);
                    int endX=(int)Math.Min(right,gx+pw),endY=(int)Math.Min(bottom,gy+ph);
                    var precinct = new JpxPrecinct(r,c,Math.Max(tx,gx*divisor*_dx[c]),Math.Max(ty,gy*divisor*_dy[c]));
                    packetsByPosition.Add(precinct);
                    for(int band=r==0?0:1;band<=(r==0?0:3);band++)
                    {
                        int hx=band&1,hy=band>>1;
                        int Coord(int x,int high) => r==0?x:x/2+((x&1)&(1-high));
                        int sx=Coord(left,hx),sy=Coord(top,hy);
                        int bw=Coord(endX,hx)-sx,bh=Coord(endY,hy)-sy;
                        if(bw==0 || bh==0) continue;
                        int cw=Math.Min(style._blockWidth,r==0?pw:pw/2),ch=Math.Min(style._blockHeight,r==0?ph:ph/2);
                        totalBlocks+=(long)Ceil(bw+sx%cw,cw)*Ceil(bh+sy%ch,ch);
                        if(totalBlocks>250000 || totalBlocks*128>budget) throw new InvalidDataException("JPEG 2000 packet state exceeds budget.");
                        var state=new JpxPacketBand(sx,sy,bw,bh,cw,ch,band,_roiShifts[c]+quant[c].Guard+quant[c].Exponent(r==0?0:3*(r-1)+band)-2,style._blockStyle,Coord(rx,hx),Coord(ry,hy));
                        list.Add(state);
                        precinct.Bands.Add(state);
                    }
                }
            }
        }
        if(Math.Max(totalBlocks,packetsByPosition.Count)*_layers>80_000_000) throw new InvalidDataException("JPEG 2000 packet workload exceeds limit.");
        var pending=new List<(JpxSegment Segment,int Length)>();
        void Packet(JpxPrecinct precinct,int layer)
        {
            cancellation.ThrowIfCancellationRequested();
            while (packets.Position == parts[part].Length && part + 1 < parts.Count)
            {
                packets = new JpxPacketReader(parts[++part]);
                sequence = 0;
            }
            if (_sop && packets.NextMarker(0xff91))
            {
                var sop = packets.Take(6).Span;
                if (U16(sop[2..]) != 4 || U16(sop[4..]) != (sequence & 65535)) throw new InvalidDataException("Invalid JPEG 2000 SOP marker.");
            }
            sequence++;
            pending.Clear();
            if(packets.Bits(1)!=0) foreach(var band in precinct.Bands) band.Header(packets,layer,pending);
            packets.Align();
            if (_eph && U16(packets.Take(2).Span) != 0xff92) throw new InvalidDataException("Missing JPEG 2000 EPH marker.");
            foreach(var piece in pending) piece.Segment.Append(packets.Take(piece.Length));
        }
        if (_progression == 0)
            for(int l=0;l<_layers;l++) foreach(var precinct in packetsByPosition) Packet(precinct,l);
        else if (_progression == 1)
        {
            foreach(var resolution in packetsByPosition.GroupBy(p=>p.Resolution))
                for(int l=0;l<_layers;l++) foreach(var precinct in resolution) Packet(precinct,l);
        }
        else
        {
            var ordered=_progression switch
            {
                2=>packetsByPosition.OrderBy(p=>p.Resolution).ThenBy(p=>p.Y).ThenBy(p=>p.X).ThenBy(p=>p.Component),
                3=>packetsByPosition.OrderBy(p=>p.Y).ThenBy(p=>p.X).ThenBy(p=>p.Component).ThenBy(p=>p.Resolution),
                _=>packetsByPosition.OrderBy(p=>p.Component).ThenBy(p=>p.Y).ThenBy(p=>p.X).ThenBy(p=>p.Resolution)
            };
            foreach(var precinct in ordered) for(int l=0;l<_layers;l++) Packet(precinct,l);
        }
        var planes = new double[_channels][];
        for (int c = 0; c < _channels; c++)
        {
            var style = coding[c];
            int w=0, h=0;
            for (int r=0; r<=style._levels; r++)
            {
                int prevW=w, prevH=h, divisor=1<<(style._levels-r);
                int rx=Ceil(Ceil(tx,_dx[c]),divisor), ry=Ceil(Ceil(ty,_dy[c]),divisor);
                w=Ceil(Ceil(ex,_dx[c]),divisor)-rx; h=Ceil(Ceil(ey,_dy[c]),divisor)-ry;
                int px=rx&1,py=ry&1;
                cancellation.ThrowIfCancellationRequested();
                var samples = new double[checked(w * h)];
                if (r > 0) for (int y = 0; y < prevH; y++) for (int x = 0; x < prevW; x++) samples[(2*y+py)*w+2*x+px] = planes[c][y * prevW + x];
                foreach(var band in bands[r,c])
                foreach (var b in band.Blocks)
                {
                    if (b.Passes == 0) continue;
                    int bandIndex = r == 0 ? 0 : 3 * (r - 1) + b.Band;
                    int gain = b.Band == 0 ? 0 : b.Band == 3 ? 2 : 1;
                    double step = style._reversible ? 1 : Math.ScaleB(1 + quant[c].Mantissa(bandIndex) / 2048d, _precision[c] + gain - quant[c].Exponent(bandIndex));
                    var decoded = new JpxCodeBlock(b.W, b.H, b.Band, style._blockStyle, cancellation).Decode(b, b.Plane, b.Passes, step, style._reversible, _roiShifts[c]);
                    if (r == 0) { for (int y = 0; y < b.H; y++) Array.Copy(decoded, y * b.W, samples, (y + b.Y) * w + b.X, b.W); continue; }
                    for (int y = 0; y < b.H; y++) for (int x = 0; x < b.W; x++) samples[(2 * (y + b.Y) + ((b.Band >> 1)^py)) * w + 2 * (x + b.X) + ((b.Band & 1)^px)] = decoded[y * b.W + x];
                }
                if (r > 0 && w != 0 && h != 0)
                {
                    for (int y = 0; y < h; y++) style.Inverse(samples,y*w,1,w,px);
                    for (int x = 0; x < w; x++) style.Inverse(samples,x,w,h,py);
                }
                planes[c] = samples;
            }
        }
        if (packets.Position != parts[part].Length || parts.Skip(part+1).Any(bytes => !bytes.IsEmpty))
            throw new InvalidDataException("Unexpected remaining JPEG 2000 packet data.");
        return planes;
    }

    private byte[] ColorPixels(double[][] planes,int tx,int ty,int ex,int ey)
    {
        int w=ex-tx,h=ey-ty;
        var output = new byte[checked(w * h * _channels * SampleBytes)];
        int outMax = (1 << SampleBits) - 1;
        void Store(int index, int channel, double sample)
        {
            int center = 1 << (_precision[channel] - 1), max = 2 * center - 1;
            int level = (int)Math.Clamp(Math.Floor(sample + center + .5), 0, max);
            if (outMax != max) level = (int)(((long)level * outMax + max / 2) / max);
            if (Precision <= 8) output[index] = (byte)level;
            else BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(index*2), (ushort)level);
        }
        for (int i = 0; i < w * h; i++)
        {
            if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            if (_subsampled)
            {
                int x=tx+i%w,y=ty+i/w;
                for (int c=0;c<_channels;c++)
                {
                    int left=Ceil(tx,_dx[c]),top=Ceil(ty,_dy[c]),stride=Ceil(ex,_dx[c])-left;
                    int offset=Math.Max(0,y/_dy[c]-top)*stride+Math.Max(0,x/_dx[c]-left);
                    if ((uint)offset >= planes[c].Length) throw new InvalidDataException("Empty JPEG 2000 component.");
                    Store(i*_channels+c,c,planes[c][offset]);
                }
            }
            else if (_transform != 0 && !(_componentCoding[0] ?? this)._reversible)
            {
                double l = planes[0][i], cb = planes[1][i], cr = planes[2][i];
                Store(3 * i, 0, l + 1.402 * cr); Store(3 * i + 1, 1, l - .344136 * cb - .714136 * cr); Store(3 * i + 2, 2, l + 1.772 * cb);
            }
            else if (_transform != 0)
            {
                double g = planes[0][i] - Math.Floor((planes[1][i] + planes[2][i]) / 4);
                Store(3 * i, 0, g + planes[2][i]); Store(3 * i + 1, 1, g); Store(3 * i + 2, 2, g + planes[1][i]);
            }
            else for (int c = 0; c < _channels; c++) Store(i * _channels + c, c, planes[c][i]);
        }
        return output;
    }

    private byte[] PackSamples(byte[] samples)
    {
        if (SampleBits >= 8) return samples;
        int rowSamples = checked(width * _channels), bits = SampleBits;
        int stride = checked((rowSamples * bits + 7) / 8);
        var packed = new byte[checked(stride * height)];
        for (int y=0; y<height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x=0; x<rowSamples; x++)
                packed[y*stride+x*bits/8] |= (byte)(samples[y*rowSamples+x] << (8-bits-(x*bits&7)));
        }
        return packed;
    }

    private void Inverse(double[] data, int start, int stride, int n,int parity)
    {
        if(n<2) {if(n==1 && parity==1) data[start]*=.5;return;}
        double Sum(int i)
        {
            int left = i == 0 ? 1 : i - 1, right = i + 1 == n ? left : i + 1;
            return data[start + left * stride] + data[start + right * stride];
        }
        if (_reversible)
        {
            for (int i = parity; i < n; i += 2) data[start + i * stride] -= Math.Floor((Sum(i) + 2) / 4);
            for (int i = 1-parity; i < n; i += 2) data[start + i * stride] += Math.Floor(Sum(i) / 2);
            return;
        }
        const double k = 1.230174104914;
        for (int i = 0; i < n; i++) data[start + i * stride] *= (i & 1) == parity ? k : 1 / k;
        void Lift(int parity, double factor) { for (int i = parity; i < n; i += 2) data[start + i * stride] -= factor * Sum(i); }
        Lift(parity, .443506852044); Lift(1-parity, .882911075531); Lift(parity, -.052980118573); Lift(1-parity, -1.58613434206);
    }
}
