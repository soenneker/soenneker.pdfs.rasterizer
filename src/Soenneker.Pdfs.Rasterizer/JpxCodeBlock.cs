using System;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxCodeBlock(int width, int height, int orientation, int style, CancellationToken cancellation)
{
    private const byte Refined = 128;
    private readonly byte[] _lastPlane = new byte[width * height];
    // Packed horizontal, vertical and diagonal significance counts. A one-cell
    // border lets each newly significant coefficient update all eight neighbours.
    private readonly byte[] _neighbours = new byte[checked((width + 2) * (height + 2))];
    private readonly int _pitch = width + 2;
    private readonly int[] _values = new int[checked(width * height)];
    private readonly bool[] _visited = new bool[width * height];
    private readonly byte[] _states = new byte[19];
    private MqDecoder _mq = null!;
    private ReadOnlyMemory<byte> _rawData;
    private int _rawOffset,_rawBits,_rawByte;
    private bool _raw;
    private int Bit(int context)
    {
        if (!_raw) return _mq.Bit(ref _states[context]);
        if (_rawBits==0)
        {
            _rawBits=_rawByte==255?7:8;
            _rawByte=_rawOffset<_rawData.Length?_rawData.Span[_rawOffset++]:255;
        }
        return (_rawByte>>--_rawBits)&1;
    }

    private void ResetContexts()
    {
        Array.Clear(_states);
        _states[0]=8; _states[17]=6; _states[18]=92;
    }
    private int At(int x, int y) => (uint)x < (uint)width && (uint)y < (uint)height ? Math.Sign(_values[y * width + x]) : 0;

    private int Context(int x, int y)
    {
        int counts = _neighbours[(y + 1) * _pitch + x + 1];
        int h = counts & 3, v = (counts >> 2) & 3, d = counts >> 4;
        if (orientation == 3) return d >= 3 ? 8 : d == 2 ? (h + v > 0 ? 7 : 6) : d == 1 ? Math.Min(h + v, 2) + 3 : Math.Min(h + v, 2);
        if (orientation == 1) (h, v) = (v, h);
        return h == 2 ? 8 : h == 1 ? (v > 0 ? 7 : d > 0 ? 6 : 5) : v == 2 ? 4 : v == 1 ? 3 : Math.Min(d, 2);
    }

    private void Significant(int x, int y, int plane)
    {
        int h = Math.Sign(At(x - 1, y) + At(x + 1, y)), v = Math.Sign(At(x, y - 1) + ((style&8)!=0 && (y&3)==3?0:At(x,y+1)));
        bool predictNegative = h < 0 || h == 0 && v < 0;
        if (predictNegative) { h = -h; v = -v; }
        int context = h == 0 ? (v == 0 ? 9 : 10) : (v < 0 ? 11 : v == 0 ? 12 : 13);
        bool negative = (Bit(context) == 1) ^ (!_raw && predictNegative);
        int center = (y + 1) * _pitch + x + 1;
        _neighbours[center - 1]++;
        _neighbours[center + 1]++;
        if ((style&8)==0 || (y&3)!=0)
        {
            _neighbours[center - _pitch] += 4;
            _neighbours[center - _pitch - 1] += 16;
            _neighbours[center - _pitch + 1] += 16;
        }
        _neighbours[center + _pitch] += 4;
        _neighbours[center + _pitch - 1] += 16;
        _neighbours[center + _pitch + 1] += 16;
        _lastPlane[y * width + x] = (byte)plane;
        _values[y * width + x] = (negative ? -1 : 1) * (1 << plane);
    }

    internal double[] Decode(JpxBlockData block, int plane, int passes, double step, bool reversible, int roiShift)
    {
        if (plane is < 0 or > 24 || passes > 3 * plane + 1) throw new InvalidDataException("Invalid JPEG 2000 coding passes.");
        int activeSegment=-1;
        ResetContexts();
        for (int p = 0; p < passes; p++)
        {
            int pass = (p + 2) % 3;
            int segment=JpxBlockData.SegmentIndex(p,style);
            if (segment!=activeSegment)
            {
                activeSegment=segment;
                _raw=(style&1)!=0 && p>=10 && pass!=2;
                var data=block.Segment(segment).Data();
                if (_raw) { _rawData=data; _rawBits=_rawOffset=_rawByte=0; }
                else _mq=new MqDecoder(data);
            }
            if (pass == 0) { plane--; Array.Clear(_visited); }
            for (int stripe = 0; stripe < height; stripe += 4)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    int end = Math.Min(stripe + 4, height), y = stripe;
                    if (pass == 2 && end - stripe == 4)
                    {
                        bool run = true;
                        for (int row = y; row < end; row++)
                        {
                            int index = row * width + x;
                            if (_visited[index] || _values[index] != 0 || Context(x, row) != 0) { run = false; break; }
                        }
                        if (run)
                        {
                            if (Bit(17) == 0) continue;
                            y += 2 * Bit(18) + Bit(18);
                            Significant(x, y++, plane);
                        }
                    }
                    for (; y < end; y++)
                    {
                        int i = y * width + x;
                        if (_visited[i]) continue;
                        if (pass == 1)
                        {
                            if (_values[i] == 0) continue;
                            if (Bit((_lastPlane[i] & Refined) != 0 ? 16 : Context(x, y) != 0 ? 15 : 14) != 0) _values[i] += Math.Sign(_values[i]) * (1 << plane);
                            _lastPlane[i] = (byte)(plane | Refined);
                        }
                        else if (_values[i] == 0)
                        {
                            int context = Context(x, y);
                            if (pass == 0 && context == 0) continue;
                            if (Bit(context) != 0) Significant(x, y, plane);
                            if (pass == 0) _visited[i] = true;
                        }
                    }
                }
            }
            if ((style&32)!=0 && pass==2 && (Bit(18)<<3|Bit(18)<<2|Bit(18)<<1|Bit(18))!=10)
                throw new InvalidDataException("Invalid JPEG 2000 segmentation symbol.");
            if ((style&2)!=0) ResetContexts();
        }
        var result = new double[_values.Length];
        for (int i = 0; i < result.Length; i++)
        {
            double midpoint = Math.ScaleB(.5, _lastPlane[i] & ~Refined);
            double magnitude = Math.Abs(_values[i]) + midpoint;
            if (roiShift > 0 && magnitude >= Math.ScaleB(1, roiShift))
                magnitude = Math.ScaleB(magnitude, -roiShift);
            if (reversible) magnitude = Math.Floor(magnitude);
            result[i] = Math.Sign(_values[i]) * magnitude * step;
        }
        return result;
    }
}
