using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Jbig2Patterns
{
    private readonly int _width, _height, _count, _stride;
    private readonly byte[] _pixels;
    internal int Bytes => _pixels.Length;

    internal Jbig2Patterns(ReadOnlyMemory<byte> data, long budget, ref long work, CancellationToken cancellation)
    {
        var span = data.Span;
        _width = span[1]; _height = span[2];
        _count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(span[3..]) + 1);
        if (_width == 0 || _height == 0 || _count > 65536 || (long)_width * _height * _count > 128000000)
            throw new InvalidDataException("Invalid JBIG2 pattern dictionary dimensions.");
        int width = checked(_width * _count);
        if ((work -= (long)width * _height) < 0) throw new InvalidDataException("JBIG2 pattern dictionary exceeds work budget.");
        _stride = (width + 7) / 8;
        if (span[0] > 7) throw new InvalidDataException("Invalid JBIG2 pattern coding flags.");
        int template = (span[0] >> 1) & 3;
        _pixels = (span[0] & 1) != 0 ? new FaxDecoder(data[7..], cancellation).DecodeMmr(width, _height, budget)
            : Jbig2GenericRegion.Bitmap(new MqDecoder(data[7..]), Jbig2GenericRegion.Contexts(template,budget), template,
                [(-_width,0),(-3,-1),(2,-2),(-2,-2)], false,width,_height,budget,cancellation);
    }

    internal byte[] Halftone(ReadOnlyMemory<byte> segment, int width, int height, long budget, ref long work, CancellationToken cancellation)
    {
        var data = segment.Span;
        int flags = data[17], op = (flags >> 4) & 7;
        bool mmr = (flags & 1) != 0, skipEnabled = (flags & 8) != 0;
        int template = (flags >> 1) & 3;
        if (mmr && (skipEnabled || template != 0)) throw new InvalidDataException("Invalid MMR halftone flags.");
        if (op > 4) throw new InvalidDataException("Invalid halftone combination operator.");
        int columns = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[18..])), rows = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[22..]));
        int x0 = BinaryPrimitives.ReadInt32BigEndian(data[26..]), y0 = BinaryPrimitives.ReadInt32BigEndian(data[30..]);
        int dx = BinaryPrimitives.ReadUInt16BigEndian(data[34..]), dy = BinaryPrimitives.ReadUInt16BigEndian(data[36..]);
        long cells = (long)rows * columns;
        if (cells < 1 || cells > 128000000 || cells > work / (_width * _height))
            throw new InvalidDataException("JBIG2 halftone grid exceeds work budget.");
        work -= cells * _width * _height;
        int bits = (int)BitOperations.Log2((uint)_count - 1) + 1;
        if (_count == 1) bits = 0;
        int stride = (width + 7) / 8, planeStride = (columns + 7) / 8;
        long planeBytes = (long)planeStride * rows;
        long planeBudget = budget - (long)stride * height - planeBytes * (bits + (skipEnabled ? 1 : 0));
        if (planeBudget < 0 || cells * bits > (mmr ? 128000000 : 16000000))
            throw new InvalidDataException("JBIG2 halftone planes exceed budget.");
        var planes = new byte[bits][];
        var fax = mmr ? new FaxDecoder(segment[38..], cancellation) : null;
        var arithmetic = mmr || bits == 0 ? null : new MqDecoder(segment[38..]);
        var contexts = arithmetic == null ? null : Jbig2GenericRegion.Contexts(template,planeBudget);
        (int X,int Y)[] adaptive = [(template < 2 ? 3 : 2,-1),(-3,-1),(2,-2),(-2,-2)];
        byte[]? skip = null;
        if (skipEnabled)
        {
            skip = new byte[checked((int)planeBytes)];
            for (int m = 0; m < rows; m++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int n = 0; n < columns; n++)
                {
                    var (x,y) = Grid(n,m);
                    if (x >= width || y >= height || x + _width <= 0 || y + _height <= 0)
                        skip[m*planeStride+n/8] |= (byte)(128 >> (n&7));
                }
            }
        }
        for (int i = bits-1; i >= 0; i--)
        {
            var plane = planes[i] = fax == null
                ? Jbig2GenericRegion.Bitmap(arithmetic!, contexts!, template, adaptive, false, columns,rows,planeBudget+planeBytes,cancellation,skip)
                : fax.DecodeMmr(columns, rows, budget);
            fax?.EndMmrPlane();
            if (i+1 < bits)
                for (int j = 0; j < plane.Length; j++) plane[j] ^= planes[i+1][j];
        }
        var result = new byte[checked(stride * height)];
        if ((flags & 128) != 0) Array.Fill(result, (byte)255);
        for (int m = 0; m < rows; m++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int n = 0; n < columns; n++)
            {
                var (x,y) = Grid(n,m);
                if (x >= width || y >= height || x + _width <= 0 || y + _height <= 0) continue;
                int index = 0;
                for (int i = bits-1; i >= 0; i--)
                    index = (index << 1) | ((planes[i][m*planeStride+n/8] >> (7-(n&7))) & 1);
                if (index >= _count) throw new InvalidDataException("JBIG2 pattern index out of range.");
                for (int row = Math.Max(0, -(int)y); row < Math.Min(_height, height-y); row++)
                for (int col = Math.Max(0, -(int)x); col < Math.Min(_width, width-x); col++)
                {
                    int source = index * _width + col;
                    bool bit = (_pixels[row*_stride + source/8] & (128 >> (source&7))) != 0;
                    int destX = (int)x + col, dest = ((int)y+row)*stride + destX/8;
                    int mask = 128 >> (destX&7);
                    bool old = (result[dest] & mask) != 0;
                    bool paint = op switch { 0 => old | bit, 1 => old & bit, 2 => old ^ bit, 3 => old == bit, _ => bit };
                    result[dest] = (byte)(paint ? result[dest] | mask : result[dest] & ~mask);
                }
            }
        }
        return result;

        (long X,long Y) Grid(int n,int m) =>
            (((long)x0 + (long)m*dy + (long)n*dx) >> 8, ((long)y0 + (long)m*dx - (long)n*dy) >> 8);
    }
}
