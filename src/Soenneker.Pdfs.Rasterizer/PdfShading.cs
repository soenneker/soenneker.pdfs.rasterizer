using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

// Axial and radial shadings with exponential or stitched color functions.
internal sealed class PdfShading
{
    private readonly double[] _coordinates, _domain;
    private readonly bool _start, _end;
    private readonly PdfColorFunction _function;
    private readonly double[]? _box;
    private readonly int _channels;

    internal PdfShading(PdfDocument doc, Dictionary<string, object> shading, Func<object, byte[]> readStream)
    {
        int type = checked((int)doc.Number(shading["/ShadingType"]));
        if (type is not (2 or 3)) throw new NotSupportedException($"Unsupported shading type {type}.");
        int channels = doc.Resolve(shading["/ColorSpace"]) switch
        {
            "/DeviceGray" => 1,
            "/DeviceRGB" => 3,
            _ => throw new NotSupportedException("Unsupported shading color space.")
        };
        _coordinates = PdfShadingFunction.Numbers(doc, shading["/Coords"], type == 2 ? 4 : 6);
        if (type == 3 && (_coordinates[2] < 0 || _coordinates[5] < 0)) throw new InvalidDataException("Negative shading radius.");
        _domain = shading.TryGetValue("/Domain", out var domain) ? PdfShadingFunction.Numbers(doc, domain, 2) : [0, 1];
        if (shading.TryGetValue("/BBox", out var box)) _box = PdfShadingFunction.Numbers(doc, box, 4);
        _channels = channels;
        if (shading.TryGetValue("/Extend", out var extend))
        {
            var ends = doc.ArrayValue(extend);
            if (ends.Count != 2) throw new InvalidDataException("Invalid shading extension flags.");
            _start = Equals(doc.Resolve(ends[0]), "true");
            _end = Equals(doc.Resolve(ends[1]), "true");
        }
        _function = new PdfShadingFunction(readStream).Parse(doc, shading["/Function"], channels);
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
        return PdfShadingFunction.Color(output);
    }
}
