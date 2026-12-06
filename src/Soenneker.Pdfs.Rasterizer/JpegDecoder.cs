using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

// Huffman-coded DCT frames (ITU-T T.81, Annexes B, C, F and G).
internal sealed class JpegDecoder(ReadOnlyMemory<byte> input, int width, int height, int channels, long budget, CancellationToken cancellation, bool blockAverage = false)
{
    private static readonly int[] Zigzag = [0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63];
    private static readonly Vector512<double>[] Basis = CreateBasis();
    private readonly int[][] _quant = new int[4][];
    private readonly JpegHuffmanTable?[,] _tables = new JpegHuffmanTable?[2, 4];
    private JpegComponent[] _components = [];
    private int _position, _restart, _maxH, _maxV, _columns, _rows, _scans;
    private int? _adobe;
    private long _scanWork;
    private bool _progressive;

    internal byte[] Decode(int? transform)
    {
        if (channels is not (1 or 3 or 4)) throw new NotSupportedException("Unsupported JPEG component count.");
        if (width <= 0 || height <= 0 || (long)width * height > 16_777_216 ||
            (long)OutputWidth * OutputHeight * channels > budget)
            throw new InvalidDataException("JPEG exceeds its image budget.");
        if (Marker() != 0xd8) throw new InvalidDataException("Missing JPEG start marker.");
        while (_position < input.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int marker = Marker();
            if (marker == 0xd9)
            {
                if (_scans == 0 || _components.Any(c => c.Precision[0] < 0)) throw new InvalidDataException("Incomplete JPEG frame.");
                return ConvertSamples(transform);
            }
            if (marker is 0xd8 or >= 0xd0 and <= 0xd7 or 1) throw new InvalidDataException("Unexpected standalone JPEG marker.");
            var segment = Segment();
            switch (marker)
            {
                case 0xc0:
                case 0xc1:
                case 0xc2:
                    Frame(segment, marker == 0xc2);
                    break;
                case 0xc4: Huffman(segment); break;
                case 0xdb: Quantization(segment); break;
                case 0xdd:
                    if (segment.Length != 2) throw new InvalidDataException("Invalid JPEG restart interval.");
                    _restart = Word(segment);
                    break;
                case 0xda: Scan(segment); break;
                case 0xee when segment.StartsWith("Adobe"u8) && segment.Length >= 12: _adobe = segment[11]; break;
                case >= 0xe0 and <= 0xef: case 0xfe: break;
                default: throw new NotSupportedException($"Unsupported JPEG marker FF{marker:X2}.");
            }
        }
        throw new InvalidDataException("Missing JPEG end marker.");
    }

    private int Marker()
    {
        if (_position >= input.Length || input.Span[_position++] != 255) throw new InvalidDataException("Expected JPEG marker.");
        while (_position < input.Length && input.Span[_position] == 255) _position++;
        if (_position >= input.Length) throw new InvalidDataException("Truncated JPEG marker.");
        return input.Span[_position++];
    }

    private static int Word(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private ReadOnlySpan<byte> Segment()
    {
        int length = Word(input.Span[_position..]);
        if (length < 2 || length > input.Length - _position) throw new InvalidDataException("Invalid JPEG segment length.");
        var segment = input.Span.Slice(_position + 2, length - 2);
        _position += length;
        return segment;
    }

    private void Frame(ReadOnlySpan<byte> data, bool progressive)
    {
        if (_components.Length != 0 || data.Length != 6 + 3 * channels || Word(data[1..]) != height || Word(data[3..]) != width || data[5] != channels)
            throw new InvalidDataException("JPEG frame and PDF dimensions or components disagree.");
        if (data[0] != 8) throw new NotSupportedException("Only 8-bit JPEG samples are supported.");
        _progressive = progressive;
        _components = new JpegComponent[channels];
        for (int i = 0; i < channels; i++)
        {
            int pos = 6 + 3 * i, id = data[pos], h = data[pos + 1] >> 4, v = data[pos + 1] & 15, q = data[pos + 2];
            if (h is < 1 or > 4 || v is < 1 or > 4 || q > 3 || Array.Exists(_components, c => c?.Id == id))
                throw new InvalidDataException("Invalid JPEG frame component.");
            _components[i] = new(id, h, v, q);
            _maxH = Math.Max(h, _maxH);
            _maxV = Math.Max(v, _maxV);
        }
        _columns = (width + 8 * _maxH - 1) / (8 * _maxH);
        _rows = (height + 8 * _maxV - 1) / (8 * _maxV);
        long storage = (long)OutputWidth * OutputHeight * channels;
        foreach (var c in _components)
        {
            c.Width = (width * c.H + _maxH - 1) / _maxH;
            c.Height = (height * c.V + _maxV - 1) / _maxV;
            c.BlocksWide = _columns * c.H;
            c.BlocksHigh = _rows * c.V;
            int length = checked(c.BlocksWide * c.BlocksHigh * 64);
            int sampleLength = blockAverage ? length / 64 : length;
            storage += (_progressive ? 2L * length : 0) + sampleLength;
            if (storage > 128L * 1024 * 1024) throw new InvalidDataException("JPEG frame exceeds decoder working memory.");
            if (_progressive) c.Blocks = new short[length];
            else c.Samples = new byte[sampleLength];
            Array.Fill(c.Precision, -1);
        }
    }

    private void Huffman(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int type = data[0] >> 4, id = data[0] & 15;
            var counts = data.Slice(1, 16);
            int count = 0;
            foreach (byte n in counts) count += n;
            if (type > 1 || id > 3 || count is 0 or > 256) throw new InvalidDataException("Invalid JPEG Huffman table.");
            _tables[type, id] = new(counts, data.Slice(17, count));
            data = data[(17 + count)..];
        }
    }

    private void Quantization(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int size = data[0] >> 4, id = data[0] & 15;
            if (size > 1 || id > 3) throw new InvalidDataException("Invalid JPEG quantizer.");
            var table = new int[64];
            for (int i = 0; i < 64; i++)
            {
                int value = size == 0 ? data[1 + i] : Word(data[(1 + i * 2)..]);
                if (value == 0) throw new InvalidDataException("Invalid zero JPEG quantizer.");
                table[Zigzag[i]] = value;
            }
            _quant[id] = table;
            data = data[(1 + 64 * (size + 1))..];
        }
    }

    private void Scan(ReadOnlySpan<byte> header)
    {
        if (++_scans > 128) throw new InvalidDataException("Too many JPEG scans.");
        int count = header[0];
        if (_components.Length == 0 || count < 1 || count > channels || header.Length != 4 + 2 * count)
            throw new InvalidDataException("Invalid JPEG scan header.");
        int first = header[^3], last = header[^2], high = header[^1] >> 4, low = header[^1] & 15;
        if (_progressive ? first > last || last > 63 || (first == 0 ? last != 0 : count != 1) || low > 13 || high != 0 && high != low + 1 :
            first != 0 || last != 63 || high != 0 || low != 0) throw new InvalidDataException("Invalid JPEG scan parameters.");
        var selected = new JpegComponent[count];
        for (int i = 0; i < count; i++)
        {
            int id = header[1 + 2 * i], tables = header[2 + 2 * i];
            var c = Array.Find(_components, v => v.Id == id) ?? throw new InvalidDataException("Unknown JPEG component.");
            if (Array.IndexOf(selected, c) >= 0 || (tables >> 4) > 3 || (tables & 15) > 3 || _quant[c.Quantization] == null)
                throw new InvalidDataException("Invalid JPEG scan table selection.");
            selected[i] = c;
            c.Quantizer ??= _quant[c.Quantization];
            _scanWork += (long)c.BlocksWide * c.BlocksHigh * (last - first + 1);
            if (_scanWork > 512_000_000) throw new InvalidDataException("JPEG scan complexity limit exceeded.");
            for (int k = first; k <= last; k++)
            {
                if (c.Precision[k] != (high == 0 ? -1 : high)) throw new InvalidDataException("Invalid JPEG successive approximation.");
                c.Precision[k] = low;
            }
            c.DcTable = _tables[0, tables >> 4];
            c.AcTable = _tables[1, tables & 15];
            c.Dc = 0;
        }
        var bits = new JpegBitReader(input, _position);
        int columns = count == 1 ? (selected[0].Width + 7) / 8 : _columns;
        int rows = count == 1 ? (selected[0].Height + 7) / 8 : _rows;
        int eob = 0, restartNumber = 0;
        Span<short> sequential = stackalloc short[64];
        for (int y = 0; y < rows; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < columns; x++)
            {
                int mcu = y * columns + x;
                if (_restart > 0 && mcu > 0 && mcu % _restart == 0)
                {
                    if (eob != 0) throw new InvalidDataException("JPEG EOB run crosses a restart.");
                    bits.Restart(restartNumber++ & 7);
                    foreach (var c in selected) c.Dc = 0;
                }
                foreach (var c in selected)
                {
                    int h = count == 1 ? 1 : c.H, v = count == 1 ? 1 : c.V;
                    for (int dy = 0; dy < v; dy++)
                        for (int dx = 0; dx < h; dx++)
                        {
                            int block = ((y * v + dy) * c.BlocksWide + x * h + dx) * 64;
                            if (_progressive) DecodeBlock(bits, c, c.Blocks.AsSpan(block, 64), first, last, high, low, ref eob);
                            else
                            {
                                sequential.Clear();
                                DecodeBlock(bits, c, sequential, first, last, high, low, ref eob);
                                InverseDct(c, y * v + dy, x * h + dx, sequential);
                            }
                        }
                }
            }
        }
        if (eob != 0) throw new InvalidDataException("JPEG EOB run exceeds scan.");
        _position = bits.Position;
    }

    private void DecodeBlock(JpegBitReader bits, JpegComponent c, Span<short> block, int first, int last, int high, int low, ref int eob)
    {
        if (first == 0)
        {
            if (high == 0)
            {
                int n = (c.DcTable ?? throw new InvalidDataException("Missing JPEG DC table.")).Read(bits);
                if (n > 11) throw new InvalidDataException("Invalid JPEG DC magnitude.");
                c.Dc += bits.Signed(n);
                block[0] = checked((short)(c.Dc * (1 << low)));
            }
            else if (bits.Bit() != 0) block[0] |= (short)(1 << low);
            if (last == 0) return;
            first = 1;
        }
        int k = first;
        while (k <= last && eob == 0)
        {
            int symbol = (c.AcTable ?? throw new InvalidDataException("Missing JPEG AC table.")).Read(bits);
            int zeros = symbol >> 4, size = symbol & 15;
            if (size == 0 && zeros != 15)
            {
                if (!_progressive && zeros != 0) throw new InvalidDataException("Invalid sequential JPEG EOB.");
                eob = (1 << zeros) + bits.Bits(zeros);
                break;
            }
            if (size > 10 || high > 0 && size > 1) throw new InvalidDataException("Invalid JPEG AC magnitude.");
            int value = size == 0 ? 0 : bits.Signed(size) * (1 << low);
            int skip = size == 0 ? 16 : zeros;
            while (k <= last)
            {
                int index = Zigzag[k];
                if (block[index] != 0) Refine(bits, block, index, low);
                else if (skip == 0) break;
                else skip--;
                k++;
                if (size == 0 && skip == 0) break;
            }
            if (skip != 0 || size > 0 && k > last) throw new InvalidDataException("JPEG AC run exceeds block.");
            if (size != 0) block[Zigzag[k++]] = checked((short)value);
        }
        if (eob > 0)
        {
            if (high > 0)
                for (; k <= last; k++) if (block[Zigzag[k]] != 0) Refine(bits, block, Zigzag[k], low);
            eob--;
        }
    }

    private static void Refine(JpegBitReader bits, Span<short> block, int index, int low)
    {
        if (bits.Bit() != 0) block[index] = checked((short)(block[index] + (block[index] < 0 ? -1 : 1) * (1 << low)));
    }

    private static Vector512<double>[] CreateBasis()
    {
        var basis = new Vector512<double>[8];
        for (int u = 0; u < 8; u++)
            for (int x = 0; x < 8; x++)
                basis[u] = basis[u].WithElement(x, .5 * (u == 0 ? 1 / Math.Sqrt(2) : 1) * Math.Cos((2 * x + 1) * u * Math.PI / 16));
        return basis;
    }

    private static byte Clamp(double value) => (byte)Math.Clamp(Math.Floor(value + .5), 0, 255);

    private byte[] ConvertSamples(int? transform)
    {
        if (_adobe is > 2 || _adobe == 2 && channels != 4 || _adobe == 1 && channels == 4 || transform is < 0 or > 1) throw new NotSupportedException("Unsupported JPEG color transform.");
        bool convert = _adobe.HasValue ? _adobe != 0 : (transform ?? (channels == 3 ? 1 : 0)) == 1;
        foreach (var c in _components)
        {
            if (!_progressive) continue;
            c.Samples = new byte[blockAverage ? c.Blocks.Length / 64 : c.Blocks.Length];
            for (int row = 0; row < (c.Height + 7) / 8; row++)
            {
                cancellation.ThrowIfCancellationRequested();
                for (int col = 0; col < (c.Width + 7) / 8; col++)
                    InverseDct(c, row, col, c.Blocks.AsSpan((row * c.BlocksWide + col) * 64, 64));
            }
            c.Blocks = [];
        }
        var result = new byte[checked(OutputWidth * OutputHeight * channels)];
        int pos = 0;
        for (int y = 0; y < OutputHeight; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < OutputWidth; x++)
            {
                byte a = Sample(_components[0], x, y);
                if (channels == 1) { result[pos++] = a; continue; }
                byte b = Sample(_components[1], x, y), c = Sample(_components[2], x, y);
                if (convert)
                {
                    byte red = Clamp(a + 1.402 * (c - 128));
                    byte green = Clamp(a - .344136 * (b - 128) - .714136 * (c - 128));
                    byte blue = Clamp(a + 1.772 * (b - 128));
                    a = channels == 4 ? (byte)(255 - red) : red;
                    b = channels == 4 ? (byte)(255 - green) : green;
                    c = channels == 4 ? (byte)(255 - blue) : blue;
                }
                result[pos++] = a;
                result[pos++] = b;
                result[pos++] = c;
                if (channels == 4) result[pos++] = Sample(_components[3], x, y);
            }
        }
        return result;
    }

    internal int OutputWidth => blockAverage ? (width + 7) / 8 : width;
    internal int OutputHeight => blockAverage ? (height + 7) / 8 : height;

    private void InverseDct(JpegComponent c, int row, int col, ReadOnlySpan<short> block)
    {
        var quant = c.Quantizer!;
        if (blockAverage)
        {
            c.Samples[row * c.BlocksWide + col] = Clamp(128 + (double)block[0] * quant[0] / 8);
            return;
        }
        if (!block[1..].ContainsAnyExcept((short)0))
        {
            byte value = Clamp(128 + (double)block[0] * quant[0] / 8);
            for (int y = 0; y < 8; y++) c.Samples.AsSpan((row * 8 + y) * c.BlocksWide * 8 + col * 8, 8).Fill(value);
            return;
        }
        Span<Vector512<double>> rows = stackalloc Vector512<double>[8];
        for (int v = 0; v < 8; v++)
        {
            var sum = Vector512<double>.Zero;
            for (int u = 0; u < 8; u++)
            {
                int i = v * 8 + u;
                if (block[i] != 0) sum += Basis[u] * (double)block[i] * quant[i];
            }
            rows[v] = sum;
        }
        for (int y = 0; y < 8; y++)
        {
            var sum = Vector512.Create(128d);
            for (int v = 0; v < 8; v++) sum += rows[v] * Basis[v][y];
            int offset = (row * 8 + y) * c.BlocksWide * 8 + col * 8;
            for (int x = 0; x < 8; x++) c.Samples[offset + x] = Clamp(sum[x]);
        }
    }

    private byte Sample(JpegComponent c, int x, int y)
    {
        int stride = blockAverage ? c.BlocksWide : c.BlocksWide * 8;
        if (c.H == _maxH && c.V == _maxV) return c.Samples[y * stride + x];
        int lastX = (blockAverage ? (c.Width + 7) / 8 : c.Width) - 1;
        int lastY = (blockAverage ? (c.Height + 7) / 8 : c.Height) - 1;
        double sx = Math.Clamp((x + .5) * c.H / _maxH - .5, 0, lastX), sy = Math.Clamp((y + .5) * c.V / _maxV - .5, 0, lastY);
        int left = (int)sx, top = (int)sy, right = Math.Min(left + 1, lastX), bottom = Math.Min(top + 1, lastY);
        double fx = sx - left, fy = sy - top;
        return Clamp((1 - fy) * ((1 - fx) * c.Samples[top * stride + left] + fx * c.Samples[top * stride + right]) +
            fy * ((1 - fx) * c.Samples[bottom * stride + left] + fx * c.Samples[bottom * stride + right]));
    }
}
