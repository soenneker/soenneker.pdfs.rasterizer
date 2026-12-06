using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class JpxCodeBlock(CancellationToken cancellation)
{
    private int _width, _height, _style;
    private const byte Refined = 128, Visited = 64;
    private byte[] _lastPlane = [];
    // Packed horizontal, vertical and diagonal significance counts. A one-cell
    // border lets each newly significant coefficient update all eight neighbours.
    private byte[] _neighbours = [];
    private int _pitch;
    private int[] _values = [];
    private readonly byte[] _states = new byte[19];
    private MqDecoder _mq = null!;
    private ReadOnlyMemory<byte> _rawData;
    private int _rawOffset,_rawBits,_rawByte;
    private bool _raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
    private int At(int x, int y) => (uint)x < (uint)_width && (uint)y < (uint)_height ? Math.Sign(_values[y * _width + x]) : 0;

    private static readonly byte[][] Contexts = [BuildContexts(0), BuildContexts(1), BuildContexts(3)];
    private byte[] _contexts = [];

    private static byte[] BuildContexts(int orientation)
    {
        var contexts = new byte[256];
        for (int counts = 0; counts < contexts.Length; counts++)
            contexts[counts] = (byte)Context(orientation, counts);
        return contexts;
    }

    private static int Context(int orientation, int counts)
    {
        int h = counts & 3, v = (counts >> 2) & 3, d = counts >> 4;
        if (orientation == 3) return d >= 3 ? 8 : d == 2 ? (h + v > 0 ? 7 : 6) : d == 1 ? Math.Min(h + v, 2) + 3 : Math.Min(h + v, 2);
        if (orientation == 1) (h, v) = (v, h);
        return h == 2 ? 8 : h == 1 ? (v > 0 ? 7 : d > 0 ? 6 : 5) : v == 2 ? 4 : v == 1 ? 3 : Math.Min(d, 2);
    }

    private void Significant(int x, int y, int plane)
    {
        int h = Math.Sign(At(x - 1, y) + At(x + 1, y)), v = Math.Sign(At(x, y - 1) + ((_style&8)!=0 && (y&3)==3?0:At(x,y+1)));
        bool predictNegative = h < 0 || h == 0 && v < 0;
        if (predictNegative) { h = -h; v = -v; }
        int context = h == 0 ? (v == 0 ? 9 : 10) : (v < 0 ? 11 : v == 0 ? 12 : 13);
        bool negative = (Bit(context) == 1) ^ (!_raw && predictNegative);
        int center = (y + 1) * _pitch + x + 1;
        _neighbours[center - 1]++;
        _neighbours[center + 1]++;
        if ((_style&8)==0 || (y&3)!=0)
        {
            _neighbours[center - _pitch] += 4;
            _neighbours[center - _pitch - 1] += 16;
            _neighbours[center - _pitch + 1] += 16;
        }
        _neighbours[center + _pitch] += 4;
        _neighbours[center + _pitch - 1] += 16;
        _neighbours[center + _pitch + 1] += 16;
        _lastPlane[y * _width + x] = (byte)plane;
        _values[y * _width + x] = (negative ? -1 : 1) * (1 << plane);
    }

    private static void Reset<T>(ref T[] buffer, int length)
    {
        if (length > buffer.Length) buffer = new T[length];
        else Array.Clear(buffer, 0, length);
    }

    internal void Decode(JpxBlockData block, int blockStyle, double step, bool reversible, int roiShift, double[] destination, int offset, int rowStride, int columnStride)
    {
        _width = block.W;
        _height = block.H;
        _style = blockStyle;
        _pitch = _width + 2;
        _contexts = Contexts[block.Band switch { 1 => 1, 3 => 2, _ => 0 }];
        int length = checked(_width * _height);
        Reset(ref _values, length);
        Reset(ref _lastPlane, length);
        Reset(ref _neighbours, checked(_pitch * (_height + 2)));
        int plane = block.Plane, passes = block.Passes;
        if (plane is < 0 or > 24 || passes > 3 * plane + 1) throw new InvalidDataException("Invalid JPEG 2000 coding passes.");
        int activeSegment=-1;
        ResetContexts();
        for (int p = 0; p < passes; p++)
        {
            int pass = (p + 2) % 3;
            int segment=JpxBlockData.SegmentIndex(p,_style);
            if (segment!=activeSegment)
            {
                activeSegment=segment;
                _raw=(_style&1)!=0 && p>=10 && pass!=2;
                var data=block.Segment(segment).Data();
                if (_raw) { _rawData=data; _rawBits=_rawOffset=_rawByte=0; }
                else _mq=new MqDecoder(data);
            }
            if (pass == 0) plane--;
            for (int stripe = 0; stripe < _height; stripe += 4)
            {
                cancellation.ThrowIfCancellationRequested();
                int end = Math.Min(stripe + 4, _height);
                if (pass == 0) Propagate(stripe, end, plane);
                else if (pass == 1) Refine(stripe, end, plane);
                else Cleanup(stripe, end, plane);
            }
            if ((_style&32)!=0 && pass==2 && (Bit(18)<<3|Bit(18)<<2|Bit(18)<<1|Bit(18))!=10)
                throw new InvalidDataException("Invalid JPEG 2000 segmentation symbol.");
            if ((_style&2)!=0) ResetContexts();
        }
        double roiThreshold = Math.ScaleB(1, roiShift);
        for (int y = 0; y < _height; y++, offset += rowStride)
        {
            int dest = offset;
            for (int x = 0; x < _width; x++, dest += columnStride)
            {
                int i = y * _width + x;
                int value = _values[i];
                double midpoint = .5 * (1 << (_lastPlane[i] & 31));
                double magnitude = Math.Abs(value) + midpoint;
                if (roiShift > 0 && magnitude >= roiThreshold)
                    magnitude = Math.ScaleB(magnitude, -roiShift);
                if (reversible) magnitude = Math.Floor(magnitude);
                destination[dest] = Math.Sign(value) * magnitude * step;
            }
        }
    }

    private void Propagate(int stripe, int end, int plane)
    {
        for (int x = 0; x < _width; x++)
        {
            int i = stripe * _width + x;
            int neighbour = (stripe + 1) * _pitch + x + 1;
            for (int y = stripe; y < end; y++, i += _width, neighbour += _pitch)
            {
                if (_values[i] != 0 || _neighbours[neighbour] == 0) continue;
                if (Bit(_contexts[_neighbours[neighbour]]) != 0) Significant(x, y, plane);
                _lastPlane[i] |= Visited;
            }
        }
    }

    private void Refine(int stripe, int end, int plane)
    {
        for (int x = 0; x < _width; x++)
        {
            int i = stripe * _width + x;
            int neighbour = (stripe + 1) * _pitch + x + 1;
            for (int y = stripe; y < end; y++, i += _width, neighbour += _pitch)
            {
                int value = _values[i];
                if (value == 0 || (_lastPlane[i] & Visited) != 0) continue;
                int context = (_lastPlane[i] & Refined) != 0 ? 16 : _neighbours[neighbour] == 0 ? 14 : 15;
                if (Bit(context) != 0) _values[i] = value + Math.Sign(value) * (1 << plane);
                _lastPlane[i] = (byte)(plane | Refined);
            }
        }
    }

    private void Cleanup(int stripe, int end, int plane)
    {
        for (int x = 0; x < _width; x++)
        {
            int y = stripe;
            if (end - stripe == 4)
            {
                while (y < end && _values[y * _width + x] == 0 && _neighbours[(y + 1) * _pitch + x + 1] == 0) y++;
                if (y == end)
                {
                    // A visited coefficient had a significant neighbour in the
                    // propagation pass. Neighbour counts only increase.
                    if (Bit(17) == 0) continue;
                    y = stripe + 2 * Bit(18) + Bit(18);
                    Significant(x, y++, plane);
                }
                else y = stripe;
            }
            for (; y < end; y++)
            {
                int i = y * _width + x;
                if ((_lastPlane[i] & Visited) != 0) _lastPlane[i] &= unchecked((byte)~Visited);
                else if (_values[i] == 0 && Bit(_contexts[_neighbours[(y + 1) * _pitch + x + 1]]) != 0)
                    Significant(x, y, plane);
            }
        }
    }
}
