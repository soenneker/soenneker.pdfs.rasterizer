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
    private int _channels, _levels, _blockWidth, _blockHeight, _guard, _transform;
    private int _layers, _progression;
    private bool _reversible;
    private byte[] _precincts = [];
    private int[] _mantissas = [];
    private int[] _exponents = [];
    private static int U16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16BigEndian(data);
    private static int U32(ReadOnlySpan<byte> data) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(data));
    internal int Channels => _channels;

    internal byte[] Decode(ReadOnlyMemory<byte> source)
    {
        int colorSpace = 0;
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
                    if (kind == 0x636f6c72)
                    {
                        if (entry.Span[0] != 1) throw new NotSupportedException("Profiled JP2 color space.");
                        colorSpace = U32(entry.Span[3..]);
                        if (colorSpace is not (16 or 17)) throw new NotSupportedException("Unsupported JP2 color space.");
                    }
                    if (kind is 0x70636c72 or 0x636d6170 or 0x63646566) throw new NotSupportedException("Mapped JP2 color or opacity channels.");
                }
            }
            source = codestream;
        }
        var data = source.Span;
        if (U16(data) != 0xff4f) throw new InvalidDataException("Missing JPEG 2000 codestream.");
        int tileEnd=0,tile=-1,tw=0,th=0,gridX=0,gridY=0,imageX=0,imageY=0,columns=0,completed=0;
        bool[] seen=[];
        byte[]? result=null;
        JpxDecoder? current=null;
        bool siz = false, cod = false, qcd = false;
        for (int pos = 2; pos < data.Length;)
        {
            int marker = U16(data[pos..]); pos += 2;
            if(marker==0xffd9)
            {
                if(pos!=data.Length || current!=null || result==null || completed!=seen.Length)
                    throw new InvalidDataException("Incomplete JPEG 2000 tile grid.");
                return result;
            }
            if(marker==0xff93)
            {
                if(!siz || !cod || !qcd || current==null || tileEnd<pos || tileEnd>data.Length-2)
                    throw new InvalidDataException("Invalid JPEG 2000 tile bounds.");
                if(colorSpace!=0 && _channels!=(colorSpace==16?3:1)) throw new InvalidDataException("JP2 channel count mismatch.");
                int tx=checked(gridX+tile%columns*tw),ty=checked(gridY+tile/columns*th);
                int ex=(int)Math.Min((long)imageX+width,(long)tx+tw),ey=(int)Math.Min((long)imageY+height,(long)ty+th);
                tx=Math.Max(tx,imageX);ty=Math.Max(ty,imageY);
                var pixels=current.DecodeTile(source.Slice(pos,tileEnd-pos),tx,ty,ex,ey);
                int rowBytes=checked((ex-tx)*_channels);
                for(int y=ty;y<ey;y++)
                    pixels.AsSpan((y-ty)*rowBytes,rowBytes).CopyTo(result.AsSpan(((y-imageY)*width+tx-imageX)*_channels,rowBytes));
                pos=tileEnd;current=null;completed++;continue;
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
                    int tiles=checked(columns*Ceil(ymax-gridY,th));
                    if(tiles>65535) throw new InvalidDataException("Too many JPEG 2000 tiles.");
                    seen=new bool[tiles];
                    _channels = U16(body[34..]);
                    if (_channels is not (1 or 3)) throw new NotSupportedException("Unsupported JPEG 2000 channel count.");
                    if ((long)width * height * _channels * 32 > budget) throw new InvalidDataException("JPEG 2000 working set exceeds budget.");
                    for (int i = 0; i < _channels; i++) if (!body.Slice(36 + 3 * i, 3).SequenceEqual(new byte[] { 7, 1, 1 })) throw new NotSupportedException("Expected unsigned full-resolution eight-bit components.");
                    result=new byte[checked(width*height*_channels)];siz = true; break;
                case 0xff52:
                    if(current!=null) throw new NotSupportedException("Tile-specific JPEG 2000 coding style.");
                    if (body.Length < 10 || body[0] > 1 || body[1] > 4 || U16(body[2..]) == 0 || body[4] > 1 || body[8] != 0 || body[9] > 1)
                        throw new NotSupportedException("Unsupported JPEG 2000 coding style.");
                    if (body.Length != 10 + (body[0] == 1 ? body[5]+1 : 0)) throw new InvalidDataException("Invalid precinct sizes.");
                    _precincts = body[10..].ToArray();
                    _layers=U16(body[2..]);_progression=body[1];
                    _reversible = body[9] == 1;
                    _levels = body[5]; _transform = body[4];
                    if (_levels > 16 || body[6] > 8 || body[7] > 8 || body[6] + body[7] > 8) throw new InvalidDataException("Invalid JPEG 2000 block dimensions.");
                    _blockWidth = 1 << (body[6] + 2); _blockHeight = 1 << (body[7] + 2);
                    cod = true; break;
                case 0xff5c:
                    if(current!=null) throw new NotSupportedException("Tile-specific JPEG 2000 quantization.");
                    int style = body[0] & 31;
                    if (style is not (0 or 2)) throw new NotSupportedException("Derived JPEG 2000 quantization.");
                    int bytesPerBand = style == 0 ? 1 : 2;
                    if ((body.Length - 1) % bytesPerBand != 0) throw new InvalidDataException("Invalid quantization steps.");
                    _guard = body[0] >> 5; _exponents = new int[(body.Length - 1) / bytesPerBand]; _mantissas = new int[_exponents.Length];
                    for (int i = 0; i < _exponents.Length; i++)
                    {
                        int value = style == 0 ? body[1 + i] << 8 : U16(body[(1 + 2 * i)..]);
                        _exponents[i] = value >> 11; _mantissas[i] = value & 2047;
                    }
                    qcd = true; break;
                case 0xff90:
                    tile=U16(body);
                    if(!siz || !cod || !qcd || current!=null || (uint)tile>=seen.Length) throw new InvalidDataException("Invalid JPEG 2000 tile header.");
                    if(body[6]!=0 || body[7]>1 || seen[tile]) throw new NotSupportedException("Multiple parts per JPEG 2000 tile.");
                    seen[tile]=true;current=this;
                    int part = U32(body[2..]); tileEnd = part == 0 ? data.Length - 2 : checked(pos - size - 2 + part); break;
                case 0xff64: break;
                default: throw new NotSupportedException($"Unsupported JPEG 2000 marker {marker:X4}.");
            }
        }
        throw new InvalidDataException("Missing JPEG 2000 tile data.");
    }

    private static ReadOnlyMemory<byte> Box(ReadOnlyMemory<byte> data, ref int pos, out int type)
    {
        int length = U32(data.Span[pos..]); type = U32(data.Span[(pos + 4)..]);
        if (length == 0) length = data.Length - pos;
        if (length == 1) throw new NotSupportedException("Extended JP2 box length.");
        var body = data.Slice(pos + 8, length - 8); pos += length; return body;
    }

    private static int Ceil(int value,int divisor) => (int)(((long)value+divisor-1)/divisor);

    private byte[] DecodeTile(ReadOnlyMemory<byte> body,int tx,int ty,int ex,int ey)
    {
        if (_exponents.Length != 1 + 3 * _levels || _transform != 0 && _channels != 3) throw new InvalidDataException("Invalid JPEG 2000 component metadata.");
        var packets = new JpxPacketReader(body);
        var bands = new List<JpxPacketBand>[_levels+1,_channels];
        var packetsByPosition = new List<JpxPrecinct>();
        long totalBlocks=0;
        for(int r=0;r<=_levels;r++)
        {
            int divisor=1<<(_levels-r);
            int rx=Ceil(tx,divisor),ry=Ceil(ty,divisor);
            int right=Ceil(ex,divisor),bottom=Ceil(ey,divisor);
            int size=_precincts.Length==0?255:_precincts[r];
            int pw=1<<(size&15),ph=1<<(size>>4);
            if(r>0 && (pw==1 || ph==1)) throw new InvalidDataException("Invalid JPEG 2000 detail precinct size.");
            for(int c=0;c<_channels;c++)
            {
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
                    var precinct = new JpxPrecinct(r,c,Math.Max(tx,gx*divisor),Math.Max(ty,gy*divisor));
                    packetsByPosition.Add(precinct);
                    for(int band=r==0?0:1;band<=(r==0?0:3);band++)
                    {
                        int hx=band&1,hy=band>>1;
                        int Coord(int x,int high) => r==0?x:x/2+((x&1)&(1-high));
                        int sx=Coord(left,hx),sy=Coord(top,hy);
                        int bw=Coord(endX,hx)-sx,bh=Coord(endY,hy)-sy;
                        if(bw==0 || bh==0) continue;
                        int cw=Math.Min(_blockWidth,r==0?pw:pw/2),ch=Math.Min(_blockHeight,r==0?ph:ph/2);
                        totalBlocks+=(long)Ceil(bw+sx%cw,cw)*Ceil(bh+sy%ch,ch);
                        if(totalBlocks>250000 || totalBlocks*128>budget) throw new InvalidDataException("JPEG 2000 packet state exceeds budget.");
                        var state=new JpxPacketBand(sx,sy,bw,bh,cw,ch,band,_guard+_exponents[r==0?0:3*(r-1)+band]-2,Coord(rx,hx),Coord(ry,hy));
                        list.Add(state);
                        precinct.Bands.Add(state);
                    }
                }
            }
        }
        if(Math.Max(totalBlocks,packetsByPosition.Count)*_layers>80_000_000) throw new InvalidDataException("JPEG 2000 packet workload exceeds limit.");
        var pending=new List<(JpxBlockData Block,int Length)>();
        void Packet(JpxPrecinct precinct,int layer)
        {
            cancellation.ThrowIfCancellationRequested();
            pending.Clear();
            if(packets.Bits(1)!=0) foreach(var band in precinct.Bands) band.Header(packets,layer,pending);
            packets.Align();
            foreach(var piece in pending) piece.Block.Append(packets.Take(piece.Length));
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
        int w = 0, h = 0;
        for (int r = 0; r <= _levels; r++)
        {
            int prevW = w, prevH = h;
            int divisor = 1 << (_levels - r);
            int rx=Ceil(tx,divisor),ry=Ceil(ty,divisor);
            w=Ceil(ex,divisor)-rx;h=Ceil(ey,divisor)-ry;
            int px=rx&1,py=ry&1;
            for (int c = 0; c < _channels; c++)
            {
                cancellation.ThrowIfCancellationRequested();
                var samples = new double[checked(w * h)];
                if (r > 0) for (int y = 0; y < prevH; y++) for (int x = 0; x < prevW; x++) samples[(2*y+py)*w+2*x+px] = planes[c][y * prevW + x];
                foreach(var band in bands[r,c])
                foreach (var b in band.Blocks)
                {
                    if (b.Passes == 0) continue;
                    int bandIndex = r == 0 ? 0 : 3 * (r - 1) + b.Band;
                    int gain = b.Band == 0 ? 0 : b.Band == 3 ? 2 : 1;
                    double step = _reversible ? 1 : Math.ScaleB(1 + _mantissas[bandIndex] / 2048d, 8 + gain - _exponents[bandIndex]);
                    var decoded = new JpxCodeBlock(b.W, b.H, b.Band, cancellation).Decode(b.Data(), b.Plane, b.Passes, step, _reversible);
                    if (r == 0) { for (int y = 0; y < b.H; y++) Array.Copy(decoded, y * b.W, samples, (y + b.Y) * w + b.X, b.W); continue; }
                    for (int y = 0; y < b.H; y++) for (int x = 0; x < b.W; x++) samples[(2 * (y + b.Y) + ((b.Band >> 1)^py)) * w + 2 * (x + b.X) + ((b.Band & 1)^px)] = decoded[y * b.W + x];
                }
                if (r > 0)
                {
                    for (int y = 0; y < h; y++) Inverse(samples,y*w,1,w,px);
                    for (int x = 0; x < w; x++) Inverse(samples,x,w,h,py);
                }
                planes[c] = samples;
            }
        }
        if (packets.Position != body.Length) throw new InvalidDataException($"Unexpected remaining JPEG 2000 packet data in tile {tx},{ty} ({packets.Position}/{body.Length}).");
        var output = new byte[checked(w * h * _channels)];
        for (int i = 0; i < w * h; i++)
        {
            if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
            if (_transform != 0 && !_reversible)
            {
                double l = planes[0][i], cb = planes[1][i], cr = planes[2][i];
                output[3 * i] = Level(l + 1.402 * cr); output[3 * i + 1] = Level(l - .344136 * cb - .714136 * cr); output[3 * i + 2] = Level(l + 1.772 * cb);
            }
            else if (_transform != 0)
            {
                double g = planes[0][i] - Math.Floor((planes[1][i] + planes[2][i]) / 4);
                output[3 * i] = Level(g + planes[2][i]); output[3 * i + 1] = Level(g); output[3 * i + 2] = Level(g + planes[1][i]);
            }
            else for (int c = 0; c < _channels; c++) output[i * _channels + c] = Level(planes[c][i]);
        }
        return output;
    }

    private static byte Level(double sample) => (byte)Math.Clamp(Math.Floor(sample + 128.5), 0, 255);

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
