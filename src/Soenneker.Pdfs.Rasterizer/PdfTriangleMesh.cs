using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfTriangleMesh
{
    private readonly List<(Vector2 Point, Vector4 Color)> _vertices = [];
    private readonly List<(int A, int B, int C)> _triangles = [];

    private readonly List<PdfMeshPatch> _patches = [];
    private readonly PdfColorFunction? _function;
    private readonly int _channels;
    private readonly PdfTintSpace? _tint;
    private readonly PdfCalibratedColor? _calibrated;
    private readonly PdfRgbProfile? _profile;

    internal PdfTriangleMesh(PdfDocument doc, Dictionary<string, object> settings, byte[] data, Func<object, byte[]> readStream)
    {

        int Int(string key) => checked((int)doc.Number(settings[key]));
        int type = Int("/ShadingType"), coordinateBits = Int("/BitsPerCoordinate"), colorBits = Int("/BitsPerComponent");
        int flagBits = type != 5 ? Int("/BitsPerFlag") : 0;
        if (coordinateBits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32) ||
            colorBits is not (1 or 2 or 4 or 8 or 12 or 16) || type != 5 && flagBits is not (2 or 4 or 8))
            throw new InvalidDataException("Invalid mesh bit depth.");
        var space=doc.Resolve(settings["/ColorSpace"]);
        int channels=PdfSampledImage.ChannelCount(doc,space);
        if (space is List<object> cs)
        {
            if (cs[0] is "/Separation" or "/DeviceN") _tint=new(doc,cs,readStream);
            else if (cs[0] is "/CalGray" or "/CalRGB" or "/Lab") _calibrated=new(doc,cs);
            else if (Equals(cs[0],"/ICCBased")) _profile=PdfRgbProfile.Load(doc,cs[1],channels,readStream);
            else throw new InvalidDataException("Invalid mesh color space.");
        }
        _channels = channels;
        if (settings.TryGetValue("/Function", out var function))
        {
            _function = new PdfShadingFunction(readStream).Parse(doc, function, channels);
            channels = 1;
        }
        if (channels>4) throw new NotSupportedException("Direct mesh colors with more than four components.");
        var decode = doc.ArrayValue(settings["/Decode"]).Select(doc.Number).ToArray();
        if (decode.Length != 4 + channels * 2) throw new InvalidDataException("Invalid mesh decode ranges.");
        int bit = 0;
        uint Read(int bits)
        {
            uint value = 0;
            for (int i = 0; i < bits; i++, bit++) value = (value << 1) | (uint)((data[bit / 8] >> (7 - (bit & 7))) & 1);
            return value;
        }
        float Decode(int bits, int offset) => (float)(decode[offset] + ((double)decode[offset + 1] - decode[offset]) * Read(bits) / ((1UL << bits) - 1));
        Vector4 ReadColor()
        {
            float first = Decode(colorBits, 4);
            return channels==1?new Vector4(first):new Vector4(first,Decode(colorBits,6),
                channels>=3?Decode(colorBits,8):0,channels==4?Decode(colorBits,10):0);
        }
        if (type >= 6)
        {
            while (bit / 8 < data.Length)
            {
                doc.Budget.Value();
                if (_patches.Count >= 16000) throw new InvalidDataException("Mesh patch count exceeds limit.");
                int flag = (int)Read(flagBits);
                if (flag > 3 || flag != 0 && _patches.Count == 0) throw new InvalidDataException("Invalid patch continuation.");
                var points = new Vector2[type == 6 ? 12 : 16];
                var colors = new Vector4[4];
                if (flag != 0)
                {
                    var previous = _patches[^1];
                    for (int i = 0; i < 4; i++) points[i] = previous.Points[(3 * flag + i) % 12];
                    colors[0] = previous.Colors[flag];
                    colors[1] = previous.Colors[(flag + 1) % 4];
                }
                for (int i = flag == 0 ? 0 : 4; i < points.Length; i++)
                    points[i] = new Vector2(Decode(coordinateBits, 0), Decode(coordinateBits, 2));
                for (int i = flag == 0 ? 0 : 2; i < 4; i++) colors[i] = ReadColor();
                bit = checked((bit + 7) & ~7);
                _patches.Add(new(points, colors));
            }
            return;
        }
        int stride = (flagBits + 2 * coordinateBits + channels * colorBits + 7) / 8;
        int count = data.Length / stride;
        if (count > 250000 || data.Length % stride != 0) throw new InvalidDataException("Invalid mesh vertex stream size.");
        int perRow = type == 5 ? Int("/VerticesPerRow") : 0;
        if (type == 5 && (perRow < 2 || count / perRow < 2 || count % perRow != 0)) throw new InvalidDataException("Invalid lattice size.");
        int pending = 0;
        for (int i = 0; i < count; i++)
        {
            doc.Budget.Value();
            bit = i * stride * 8;
            uint flag = Read(flagBits);
            var point = new Vector2(Decode(coordinateBits, 0), Decode(coordinateBits, 2));
            _vertices.Add((point, ReadColor()));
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
        foreach (var indices in _triangles)
            Triangle(_vertices[indices.A], _vertices[indices.B], _vertices[indices.C]);
        int steps = 1;
        foreach (var patch in _patches) steps = Math.Max(steps, patch.Steps(matrix));
        if (_patches.Count > 0)
        {
            var previous = new (Vector2, Vector4)[steps + 1];
            var current = new (Vector2, Vector4)[steps + 1];
            foreach (var patch in _patches)
            {
                for (int y = 0; y <= steps; y++)
                {
                    spend((steps + 1) * 12);
                    for (int x = 0; x <= steps; x++)
                        current[x] = patch.At((float)x / steps, (float)y / steps);
                    if (y > 0) for (int x = 1; x <= steps; x++)
                    {
                        Triangle(previous[x - 1], previous[x], current[x - 1]);
                        Triangle(previous[x], current[x], current[x - 1]);
                    }
                    (current, previous) = (previous, current);
                }
            }
        }

        void Triangle((Vector2, Vector4) first, (Vector2, Vector4) second, (Vector2, Vector4) third)
        {
            Span<double> output = stackalloc double[_channels];
            var (a, ca) = first; var (b, cb) = second; var (c, cc) = third;
            a = Vector2.Transform(a, matrix); b = Vector2.Transform(b, matrix); c = Vector2.Transform(c, matrix);
            double area = Edge(a, b, c);
            if (!double.IsFinite(area)) throw new InvalidDataException("Invalid transformed mesh.");
            if (area == 0) return;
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
                    if (_function!=null) _function(interpolated.X,output);
                    else
                    {
                        output[0]=interpolated.X;
                        if (_channels>=2) output[1]=interpolated.Y;
                        if (_channels>=3) output[2]=interpolated.Z;
                        if (_channels>=4) output[3]=interpolated.W;
                    }
                    if (_tint?.Invisible==true) continue;
                    int color=_calibrated?.Convert(output)??_tint?.Convert(output)??
                        PdfShadingFunction.Color(output,_profile);
                    pixel(x,y,color);
                }
            }
        }
    }
}
