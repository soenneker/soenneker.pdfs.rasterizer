using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

// Part 1 reversible coding with one quality layer, one tile and default precincts.
internal sealed class JpxDecoder(int width, int height, long budget, CancellationToken cancellation)
{
    private int _channels, _levels, _blockWidth, _blockHeight, _guard, _transform;
    private bool _reversible;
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
        int tileEnd = 0;
        bool siz = false, cod = false, qcd = false;
        for (int pos = 2; pos < data.Length;)
        {
            int marker = U16(data[pos..]); pos += 2;
            if (marker == 0xff93)
            {
                if (!siz || !cod || !qcd || tileEnd != data.Length - 2 || U16(data[tileEnd..]) != 0xffd9) throw new InvalidDataException("Invalid JPEG 2000 tile bounds.");
                if (colorSpace != 0 && _channels != (colorSpace == 16 ? 3 : 1)) throw new InvalidDataException("JP2 channel count mismatch.");
                return DecodeTile(source.Slice(pos, tileEnd - pos));
            }
            int size = U16(data[pos..]);
            var body = data.Slice(pos + 2, size - 2); pos += size;
            switch (marker)
            {
                case 0xff51:
                    if (siz || width <= 0 || height <= 0 || U32(body[2..]) != width || U32(body[6..]) != height) throw new InvalidDataException("JPEG 2000 image size mismatch.");
                    if (U32(body[10..]) != 0 || U32(body[14..]) != 0 || U32(body[18..]) < width || U32(body[22..]) < height ||
                       U32(body[26..]) != 0 || U32(body[30..]) != 0) throw new NotSupportedException("Tiled or offset JPEG 2000 image.");
                    _channels = U16(body[34..]);
                    if (_channels is not (1 or 3)) throw new NotSupportedException("Unsupported JPEG 2000 channel count.");
                    if ((long)width * height * _channels * 32 > budget) throw new InvalidDataException("JPEG 2000 working set exceeds budget.");
                    for (int i = 0; i < _channels; i++) if (!body.Slice(36 + 3 * i, 3).SequenceEqual(new byte[] { 7, 1, 1 })) throw new NotSupportedException("Expected unsigned full-resolution eight-bit components.");
                    siz = true; break;
                case 0xff52:
                    if (body.Length != 10 || body[0] != 0 || body[1] != 0 || U16(body[2..]) != 1 || body[4] > 1 || body[8] != 0 || body[9] > 1)
                        throw new NotSupportedException("Unsupported JPEG 2000 coding style.");
                    _reversible = body[9] == 1;
                    _levels = body[5]; _transform = body[4];
                    if (_levels > 16 || body[6] > 8 || body[7] > 8 || body[6] + body[7] > 8) throw new InvalidDataException("Invalid JPEG 2000 block dimensions.");
                    _blockWidth = 1 << (body[6] + 2); _blockHeight = 1 << (body[7] + 2);
                    cod = true; break;
                case 0xff5c:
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
                    if (U16(body) != 0 || body[6] != 0 || body[7] > 1 || tileEnd != 0) throw new NotSupportedException("Multiple JPEG 2000 tile parts.");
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

    private byte[] DecodeTile(ReadOnlyMemory<byte> body)
    {
        if (_exponents.Length != 1 + 3 * _levels || _transform != 0 && _channels != 3) throw new InvalidDataException("Invalid JPEG 2000 component metadata.");
        var packets = new JpxPacketReader(body);
        var planes = new double[_channels][];
        int w = 0, h = 0;
        for (int r = 0; r <= _levels; r++)
        {
            int prevW = w, prevH = h;
            int divisor = 1 << (_levels - r);
            w = (width + divisor - 1) / divisor; h = (height + divisor - 1) / divisor;
            for (int c = 0; c < _channels; c++)
            {
                cancellation.ThrowIfCancellationRequested();
                bool present = packets.Bits(1) != 0;
                var blocks = new List<(int X, int Y, int W, int H, int Band, int Passes, int Plane, int Length)>();
                for (int band = r == 0 ? 0 : 1; band <= (r == 0 ? 0 : 3); band++)
                {
                    int bw = r == 0 ? w : (band & 1) != 0 ? w - prevW : prevW;
                    int bh = r == 0 ? h : (band & 2) != 0 ? h - prevH : prevH;
                    if (bw == 0 || bh == 0 || !present) continue;
                    int cols = (bw + _blockWidth - 1) / _blockWidth, rows = (bh + _blockHeight - 1) / _blockHeight;
                    if ((long)cols * rows > 250000 || bw > 32768 || bh > 32768) throw new NotSupportedException("Oversized JPEG 2000 precinct.");
                    var inclusion = new JpxTagTree(cols, rows);
                    var zeros = new JpxTagTree(cols, rows);
                    for (int by = 0; by < rows; by++)
                        for (int bx = 0; bx < cols; bx++)
                        {
                            if (inclusion.Read(packets, bx, by, 1) != 0) continue;
                            int zeroPlanes = zeros.Read(packets, bx, by, 32);
                            if (zeroPlanes >= 32) throw new InvalidDataException("Invalid JPEG 2000 zero bit planes.");
                            var block = packets.Block(zeroPlanes);
                            int x = bx * _blockWidth, y = by * _blockHeight;
                            blocks.Add((x, y, Math.Min(_blockWidth, bw - x), Math.Min(_blockHeight, bh - y), band, block.Passes,
                                _guard + _exponents[r == 0 ? 0 : 3 * (r - 1) + band] - 2 - block.ZeroPlanes, block.Length));
                        }
                }
                packets.Align();
                var samples = new double[checked(w * h)];
                if (r > 0) for (int y = 0; y < prevH; y++) for (int x = 0; x < prevW; x++) samples[2 * y * w + 2 * x] = planes[c][y * prevW + x];
                foreach (var b in blocks)
                {
                    if (b.Passes == 0) continue;
                    int bandIndex = r == 0 ? 0 : 3 * (r - 1) + b.Band;
                    int gain = b.Band == 0 ? 0 : b.Band == 3 ? 2 : 1;
                    double step = _reversible ? 1 : Math.ScaleB(1 + _mantissas[bandIndex] / 2048d, 8 + gain - _exponents[bandIndex]);
                    var decoded = new JpxCodeBlock(b.W, b.H, b.Band, cancellation).Decode(packets.Take(b.Length), b.Plane, b.Passes, step, _reversible);
                    if (r == 0) { for (int y = 0; y < b.H; y++) Array.Copy(decoded, y * b.W, samples, (y + b.Y) * w + b.X, b.W); continue; }
                    for (int y = 0; y < b.H; y++) for (int x = 0; x < b.W; x++) samples[(2 * (y + b.Y) + (b.Band >> 1)) * w + 2 * (x + b.X) + (b.Band & 1)] = decoded[y * b.W + x];
                }
                if (r > 0)
                {
                    for (int y = 0; y < h; y++) Inverse(samples, y * w, 1, w);
                    for (int x = 0; x < w; x++) Inverse(samples, x, w, h);
                }
                planes[c] = samples;
            }
        }
        if (packets.Position != body.Length) throw new InvalidDataException("Unexpected remaining JPEG 2000 packet data.");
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

    private void Inverse(double[] data, int start, int stride, int n)
    {
        if (n < 2) return;
        double Sum(int i)
        {
            int left = i == 0 ? 1 : i - 1, right = i + 1 == n ? left : i + 1;
            return data[start + left * stride] + data[start + right * stride];
        }
        if (_reversible)
        {
            for (int i = 0; i < n; i += 2) data[start + i * stride] -= Math.Floor((Sum(i) + 2) / 4);
            for (int i = 1; i < n; i += 2) data[start + i * stride] += Math.Floor(Sum(i) / 2);
            return;
        }
        const double k = 1.230174104914;
        for (int i = 0; i < n; i++) data[start + i * stride] *= (i & 1) == 0 ? k : 1 / k;
        void Lift(int parity, double factor) { for (int i = parity; i < n; i += 2) data[start + i * stride] -= factor * Sum(i); }
        Lift(0, .443506852044); Lift(1, .882911075531); Lift(0, -.052980118573); Lift(1, -1.58613434206);
    }
}
