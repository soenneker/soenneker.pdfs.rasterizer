using System;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfMeshPatch(Vector2[] points, Vector3[] colors)
{
    internal Vector2[] Points => points;
    internal Vector3[] Colors => colors;

    internal int Steps(Matrix3x2 transform)
    {
        float extent = 0;
        for (int i = 1; i < points.Length; i++)
            extent = Math.Max(extent, Vector2.TransformNormal(points[i] - points[0], transform).Length());
        if (!float.IsFinite(extent) || extent > 1000000) throw new InvalidDataException("Excessive transformed patch extent.");
        return Math.Clamp((int)Math.Ceiling(4 * Math.Sqrt(extent)), 8, 512);
    }

    private static Vector2 Cubic(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float t)
    {
        float s = 1 - t;
        return (s*s*s)*a + (3*s*s*t)*b + (3*s*t*t)*c + (t*t*t)*d;
    }

    internal (Vector2, Vector3) At(float u, float v)
    {
        var left = Cubic(points[0], points[1], points[2], points[3], v);
        var right = Cubic(points[9], points[8], points[7], points[6], v);
        Vector2 point;
        if (points.Length == 16)
        {
            var innerLeft = Cubic(points[11], points[12], points[13], points[4], v);
            var innerRight = Cubic(points[10], points[15], points[14], points[5], v);
            point = Cubic(left, innerLeft, innerRight, right, u);
        }
        else
        {
            var bottom = Cubic(points[0], points[11], points[10], points[9], u);
            var top = Cubic(points[3], points[4], points[5], points[6], u);
            var bilinear = Vector2.Lerp(Vector2.Lerp(points[0], points[9], u), Vector2.Lerp(points[3], points[6], u), v);
            point = Vector2.Lerp(left, right, u) + Vector2.Lerp(bottom, top, v) - bilinear;
        }
        var color = Vector3.Lerp(Vector3.Lerp(colors[0], colors[3], u), Vector3.Lerp(colors[1], colors[2], u), v);
        return (point, color);
    }
}
