using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

// Axial and radial shadings with exponential or stitched color functions.
internal sealed class PdfShading
{
    private readonly double[] _coordinates, _domain;
    private readonly bool _start, _end;
    private int _functionCount;
    private readonly PdfColorFunction _function;
    private readonly double[]? _box;
    private readonly int _channels;

    internal PdfShading(PdfDocument doc, Dictionary<string, object> shading)
    {
        int type = checked((int)doc.Number(shading["/ShadingType"]));
        if (type is not (2 or 3)) throw new NotSupportedException($"Unsupported shading type {type}.");
        int channels = doc.Resolve(shading["/ColorSpace"]) switch
        {
            "/DeviceGray" => 1,
            "/DeviceRGB" => 3,
            _ => throw new NotSupportedException("Unsupported shading color space.")
        };
        _coordinates = Numbers(doc, shading["/Coords"], type == 2 ? 4 : 6);
        if (type == 3 && (_coordinates[2] < 0 || _coordinates[5] < 0)) throw new InvalidDataException("Negative shading radius.");
        _domain = shading.TryGetValue("/Domain", out var domain) ? Numbers(doc, domain, 2) : [0, 1];
        if (shading.TryGetValue("/BBox", out var box)) _box = Numbers(doc, box, 4);
        _channels = channels;
        if (shading.TryGetValue("/Extend", out var extend))
        {
            var ends = doc.ArrayValue(extend);
            if (ends.Count != 2) throw new InvalidDataException("Invalid shading extension flags.");
            _start = Equals(doc.Resolve(ends[0]), "true");
            _end = Equals(doc.Resolve(ends[1]), "true");
        }
        object functions = doc.Resolve(shading["/Function"]);
        if (functions is List<object> list)
        {
            if (list.Count != channels) throw new InvalidDataException("Invalid shading function count.");
            var transforms = list.Select(f => Function(doc, doc.Dictionary(f), 1, 0)).ToArray();
            _function = (t, output) => { for (int i = 0; i < channels; i++) transforms[i](t, output.Slice(i, 1)); };
        }
        else _function = Function(doc, (Dictionary<string, object>)functions, channels, 0);
    }

    private static double[] Numbers(PdfDocument doc, object value, int length)
    {
        var values = doc.ArrayValue(value);
        if (values.Count != length) throw new InvalidDataException("Invalid shading parameter count.");
        return values.Select(n => (double)doc.Number(n)).ToArray();
    }

    private PdfColorFunction Function(PdfDocument doc, Dictionary<string, object> data, int channels, int depth)
    {
        if (depth > 8 || ++_functionCount > 512) throw new InvalidDataException("Shading function nesting limit exceeded.");
        double[] domain = Numbers(doc, data["/Domain"], 2);
        if (domain[0] >= domain[1]) throw new InvalidDataException("Invalid function domain.");
        double[]? range = data.TryGetValue("/Range", out var bounds) ? Numbers(doc, bounds, 2 * channels) : null;
        PdfColorFunction evaluate;
        switch (doc.Number(data["/FunctionType"]))
        {
            case 2:
                var c0 = data.TryGetValue("/C0", out var a) ? Numbers(doc, a, channels) : channels == 1 ? [0d] : throw new InvalidDataException("Missing shading endpoints.");
                var c1 = data.TryGetValue("/C1", out var b) ? Numbers(doc, b, channels) : channels == 1 ? [1d] : throw new InvalidDataException("Missing shading endpoints.");
                double exponent = doc.Number(data["/N"]);
                evaluate = (x, result) =>
                {
                    double p = exponent == 1 ? x : Math.Pow(x, exponent);
                    if (!double.IsFinite(p)) throw new InvalidDataException("Invalid exponential shading function.");
                    for (int i = 0; i < channels; i++) result[i] = c0[i] + p * (c1[i] - c0[i]);
                };
                break;
            case 3:
                var parts = doc.ArrayValue(data["/Functions"]);
                if (parts.Count is < 1 or > 256) throw new InvalidDataException("Invalid stitching function count.");
                var functions = parts.Select(p => Function(doc, doc.Dictionary(p), channels, depth + 1)).ToArray();
                var splits = Numbers(doc, data["/Bounds"], parts.Count - 1);
                var encode = Numbers(doc, data["/Encode"], 2 * parts.Count);
                double previous = domain[0];
                foreach (double split in splits)
                {
                    if (split <= previous || split >= domain[1]) throw new InvalidDataException("Invalid shading bounds.");
                    previous = split;
                }
                evaluate = (x, result) =>
                {
                    int index = Array.BinarySearch(splits, x);
                    index = index >= 0 ? index + 1 : ~index;
                    double lo = index == 0 ? domain[0] : splits[index - 1], hi = index == splits.Length ? domain[1] : splits[index];
                    double u = (x - lo) / (hi - lo);
                    functions[index](encode[2 * index] * (1 - u) + encode[2 * index + 1] * u, result);
                };
                break;
            default: throw new NotSupportedException("Unsupported PDF shading function.");
        }
        return (x, result) =>
        {
            evaluate(Math.Clamp(x, domain[0], domain[1]), result);
            if (range != null)
                for (int i = 0; i < channels; i++) result[i] = Math.Clamp(result[i], range[2 * i], range[2 * i + 1]);
        };
    }

    private static int Color(ReadOnlySpan<double> values)
    {
        int color = 0;
        foreach (double v in values) color = (color << 8) + (int)Math.Floor(Math.Clamp(v, 0, 1) * 255 + .5);
        return values.Length == 1 ? color * 0x010101 : color;
    }

    internal int? At(Vector2 point)
    {
        if (_box != null && (point.X < _box[0] || point.Y < _box[1] || point.X > _box[2] || point.Y > _box[3])) return null;
        double px = point.X - _coordinates[0], py = point.Y - _coordinates[1];
        bool radial = _coordinates.Length == 6;
        int next = radial ? 3 : 2;
        double dx = _coordinates[next] - _coordinates[0], dy = _coordinates[next + 1] - _coordinates[1];
        double t;
        if (!radial)
        {
            double length = dx * dx + dy * dy;
            if (length == 0) return null;
            t = (px * dx + py * dy) / length;
        }
        else
        {
            double radius = _coordinates[2], dr = _coordinates[5] - radius;
            double a = dx * dx + dy * dy - dr * dr, b = -2 * (px * dx + py * dy + radius * dr), c = px * px + py * py - radius * radius;
            bool Valid(double root) => radius + root * dr >= 0 && (root >= 0 || _start) && (root <= 1 || _end);
            if (Math.Abs(a) < 1e-12)
            {
                if (b == 0 || !Valid(t = -c / b)) return null;
            }
            else
            {
                double disc = b * b - 4 * a * c;
                if (disc < 0) return null;
                double root = Math.Sqrt(disc);
                double r1 = (-b - root) / (2 * a), r2 = (-b + root) / (2 * a);
                t = Math.Max(r1, r2);
                if (!Valid(t) && !Valid(t = Math.Min(r1, r2))) return null;
            }
        }
        if (t < 0 && !_start || t > 1 && !_end) return null;
        t = Math.Clamp(t, 0, 1);
        Span<double> output = stackalloc double[_channels];
        _function(_domain[0] + t * (_domain[1] - _domain[0]), output);
        return Color(output);
    }
}
