using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfTriangleMesh
{
    private readonly List<(Vector2 Point, Vector3 Color)> _vertices = [];
    private readonly List<(int A, int B, int C)> _triangles = [];

    private readonly PdfColorFunction? _function;
    private readonly int _channels;

    internal PdfTriangleMesh(PdfDocument doc, Dictionary<string, object> settings, byte[] data, Func<object, byte[]> readStream)
    {
        PdfDocument.Reject(settings, "/BBox");
        int Int(string key) => checked((int)doc.Number(settings[key]));
        int type = Int("/ShadingType"), coordinateBits = Int("/BitsPerCoordinate"), colorBits = Int("/BitsPerComponent");
        int flagBits = type == 4 ? Int("/BitsPerFlag") : 0;
        if (coordinateBits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32) ||
            colorBits is not (1 or 2 or 4 or 8 or 12 or 16) || type == 4 && flagBits is not (2 or 4 or 8))
            throw new InvalidDataException("Invalid mesh bit depth.");
        int channels = doc.Resolve(settings["/ColorSpace"]) switch
        {
            "/DeviceRGB" => 3,
            "/DeviceGray" => 1,
            _ => throw new NotSupportedException("Unsupported mesh color space.")
        };
        _channels = channels;
        if (settings.TryGetValue("/Function", out var function))
        {
            _function = new PdfShadingFunction(readStream).Parse(doc, function, channels);
            channels = 1;
        }
        var decode = doc.ArrayValue(settings["/Decode"]).Select(doc.Number).ToArray();
        if (decode.Length != 4 + channels * 2) throw new InvalidDataException("Invalid mesh decode ranges.");
        int stride = (flagBits + 2 * coordinateBits + channels * colorBits + 7) / 8;
        int count = data.Length / stride;
        if (count > 250000 || data.Length % stride != 0) throw new InvalidDataException("Invalid mesh vertex stream size.");
        int perRow = type == 5 ? Int("/VerticesPerRow") : 0;
        if (type == 5 && (perRow < 2 || count / perRow < 2 || count % perRow != 0)) throw new InvalidDataException("Invalid lattice size.");
        int bit = 0;
        uint Read(int bits)
        {
            uint value = 0;
            for (int i = 0; i < bits; i++, bit++) value = (value << 1) | (uint)((data[bit / 8] >> (7 - (bit & 7))) & 1);
            return value;
        }
        float Decode(int bits, int offset) => (float)(decode[offset] + ((double)decode[offset + 1] - decode[offset]) * Read(bits) / ((1UL << bits) - 1));
        int pending = 0;
        for (int i = 0; i < count; i++)
        {
            doc.Budget.Value();
            bit = i * stride * 8;
            uint flag = Read(flagBits);
            var point = new Vector2(Decode(coordinateBits, 0), Decode(coordinateBits, 2));
            float first = Decode(colorBits, 4);
            var color = channels == 1 ? new Vector3(first) : new Vector3(first, Decode(colorBits, 6), Decode(colorBits, 8));
            _vertices.Add((point, color));
            if (type == 5)
            {
                if (i >= perRow && i % perRow > 0)
                {
                    _triangles.Add((i - perRow - 1, i - perRow, i - 1));
                    _triangles.Add((i - perRow, i - 1, i));
                }
            }
            else if (pending != 0)
            {
                if (--pending == 0) _triangles.Add((i - 2, i - 1, i));
            }
            else if (flag == 0) pending = 2;
            else
            {
                if (_triangles.Count == 0 || flag > 2) throw new InvalidDataException("Invalid triangle connectivity.");
                var previous = _triangles[^1];
                _triangles.Add((flag == 1 ? previous.B : previous.A, previous.C, i));
            }
        }
        if (pending != 0) throw new InvalidDataException("Incomplete mesh triangle.");
    }

    internal void Draw(Matrix3x2 matrix, int width, int height, Action<long> spend, Action<int, int, int> pixel)
    {
        static double Edge(Vector2 a, Vector2 b, Vector2 p) => ((double)b.X - a.X) * (p.Y - a.Y) - ((double)b.Y - a.Y) * (p.X - a.X);
        static bool Owns(Vector2 a, Vector2 b) => a.Y < b.Y || a.Y == b.Y && a.X > b.X;
        Span<double> output = stackalloc double[_channels];
        foreach (var indices in _triangles)
        {
            var (a, ca) = _vertices[indices.A]; var (b, cb) = _vertices[indices.B]; var (c, cc) = _vertices[indices.C];
            a = Vector2.Transform(a, matrix); b = Vector2.Transform(b, matrix); c = Vector2.Transform(c, matrix);
            double area = Edge(a, b, c);
            if (!double.IsFinite(area)) throw new InvalidDataException("Invalid transformed mesh.");
            if (area == 0) continue;
            if (area < 0) { (b, c) = (c, b); (cb, cc) = (cc, cb); area = -area; }
            var lo = Vector2.Clamp(Vector2.Min(a, Vector2.Min(b, c)), Vector2.Zero, new(width, height));
            var hi = Vector2.Clamp(Vector2.Max(a, Vector2.Max(b, c)), Vector2.Zero, new(width, height));
            for (int y = (int)lo.Y; y < (int)Math.Ceiling(hi.Y); y++)
            {
                spend(1 + (int)Math.Ceiling(hi.X) - (int)lo.X);
                for (int x = (int)lo.X; x < (int)Math.Ceiling(hi.X); x++)
                {
                    var p = new Vector2(x + .5f, y + .5f);
                    double u = Edge(b, c, p), v = Edge(c, a, p), w = Edge(a, b, p);
                    if (u < 0 || v < 0 || w < 0 || u == 0 && !Owns(b, c) || v == 0 && !Owns(c, a) || w == 0 && !Owns(a, b)) continue;
                    var interpolated = ca * (float)(u / area) + cb * (float)(v / area) + cc * (float)(w / area);
                    if (_function != null)
                    {
                        _function(interpolated.X, output);
                        pixel(x, y, PdfShadingFunction.Color(output));
                        continue;
                    }
                    var rgb = Vector3.Clamp(interpolated, Vector3.Zero, Vector3.One) * 255;
                    pixel(x, y, ((int)MathF.Round(rgb.X) << 16) | ((int)MathF.Round(rgb.Y) << 8) | (int)MathF.Round(rgb.Z));
                }
            }
        }
    }
}
